using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Solovix.Core.Config;

namespace Solovix.Core.Connections;

public sealed record ClientStatus(ClientTool Tool, ClientState State, string File, bool Running, string? Error);

/// <summary>A change worked out but not written yet: what the preview shows and what Apply writes.</summary>
public sealed record ClientPlan(ClientTool Tool, ClientAction Action, string File, bool Existed, string Before, ClientEdit Edit, bool Running)
{
    public bool HasChanges => Edit.Text != Before;
}

/// <summary>
/// Connects the tools in <see cref="Tools"/> to the gateway. Reads and writes only the tool's own
/// settings file; before every write the old file is copied to
/// %APPDATA%\Solovix\backups\connect\&lt;tool&gt;\&lt;time&gt;\, and what Solovix changed is kept in
/// connections.json so Disconnect can put the old values back. The App and the CLI both use this class.
/// </summary>
public sealed class ClientConnections(ClientPaths clients, ConfigPaths solovix)
{
    public static IReadOnlyList<ClientTool> Tools { get; } =
    [
        new VsCodeTool("vscode", "VS Code (Copilot)", "Code", "Code", "code", "copilot"),
        new VsCodeTool("vscode-insiders", "VS Code Insiders (Copilot)", "Code - Insiders", "Code - Insiders", "insiders"),
        new ContinueTool(),
        new ClaudeCodeTool(),
        new CodexTool(),
        new OpencodeTool(),
        new AiderTool()
    ];

    public ClientPaths Clients { get; } = clients;
    public string StateFile => Path.Combine(solovix.DataDirectory, "connections.json");
    public string BackupDirectory => Path.Combine(solovix.DataDirectory, "backups", "connect");

    /// <summary>Exact id or alias, then id prefix, then id/name substring. Null with candidates when ambiguous or unknown.</summary>
    public static (ClientTool? Tool, IReadOnlyList<string> Candidates) Find(string query)
    {
        var q = query.Trim().ToLowerInvariant();
        var exact = Tools.FirstOrDefault(t => t.Id == q || t.Aliases.Contains(q));
        if (exact is not null) return (exact, [exact.Id]);
        foreach (var test in new Func<ClientTool, bool>[]
                 {
                     t => t.Id.StartsWith(q, StringComparison.Ordinal),
                     t => t.Id.Contains(q, StringComparison.Ordinal) || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                 })
        {
            var hits = Tools.Where(test).ToList();
            if (hits.Count == 1) return (hits[0], [hits[0].Id]);
            if (hits.Count > 1) return (null, hits.Select(t => t.Id).ToList());
        }
        return (null, []);
    }

    public ClientStatus Status(ClientTool tool, int port)
    {
        var file = tool.ConfigFile(Clients);
        if (!tool.IsInstalled(Clients)) return new ClientStatus(tool, ClientState.NotInstalled, file, false, null);
        try
        {
            var (text, _) = Read(file);
            tool.Validate(text);
            return new ClientStatus(tool, tool.State(text, port), file, IsRunning(tool), tool.Blocker(Clients));
        }
        catch (Exception e) when (e is ClientConfigException or IOException or UnauthorizedAccessException)
        {
            return new ClientStatus(tool, ClientState.NotConnected, file, IsRunning(tool), e.Message);
        }
    }

    public IReadOnlyList<ClientStatus> StatusAll(int port) => Tools.Select(t => Status(t, port)).ToList();

    /// <summary>Works out the new file text. Throws <see cref="ClientConfigException"/> (nothing is written) if the file cannot be read or edited.</summary>
    public ClientPlan Plan(ClientTool tool, ClientAction action, GatewayTarget gw)
    {
        var file = tool.ConfigFile(Clients);
        if (tool.Blocker(Clients) is { } blocker) throw new ClientConfigException(blocker);
        if (action == ClientAction.Connect && tool.NeedsModel && string.IsNullOrWhiteSpace(gw.Model)) throw new ClientConfigException($"{tool.Name} needs a model.");
        if (action == ClientAction.Connect && gw.Models.Count == 0 && gw.Model is null) throw new ClientConfigException("No models to add.");
        if (action == ClientAction.Reset && !tool.CanReset) throw new ClientConfigException($"{tool.Name} has nothing to reset.");

        var (before, existed) = Read(file);
        tool.Validate(before);
        var edit = action switch
        {
            ClientAction.Connect => tool.Connect(before, gw.Models.Count == 0 ? gw with { Models = [gw.Model!] } : gw),
            ClientAction.Disconnect => tool.Disconnect(before, LoadRecord(tool.Id), gw.Port),
            _ => tool.Reset(before)
        };
        tool.Validate(edit.Text);
        return new ClientPlan(tool, action, file, existed, before, edit, IsRunning(tool));
    }

    /// <summary>Writes a plan: backup, the new file, then the state file. Returns the backup folder (null when there was no old file).</summary>
    public string? Apply(ClientPlan plan)
    {
        var (current, existed) = Read(plan.File);
        if (current != plan.Before || existed != plan.Existed) throw new ClientConfigException($"{plan.File} changed since the preview; try again.");

        string? backup = null;
        if (plan.HasChanges)
        {
            if (existed) backup = Backup(plan.Tool, plan.File);
            // A file left with nothing in it (Solovix made it, then took its part out) is removed.
            if (plan.Edit.Text.Trim().Length == 0) File.Delete(plan.File);
            else Write(plan.File, plan.Edit.Text);
        }

        var state = LoadState();
        if (plan.Action == ClientAction.Connect)
        {
            var old = state[plan.Tool.Id] as JsonObject;
            var previous = old?["previous"] as JsonObject ?? new JsonObject();
            foreach (var (key, value) in plan.Edit.Previous)
            {
                if (!previous.ContainsKey(key)) previous[key] = value; // the value from before Solovix first touched it
            }
            state[plan.Tool.Id] = new JsonObject
            {
                ["file"] = plan.File,
                ["connected_at"] = DateTimeOffset.Now.ToString("o"),
                ["previous"] = previous.DeepClone(),
                ["written"] = new JsonObject(plan.Edit.Written.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value)))
            };
        }
        else
        {
            state.Remove(plan.Tool.Id);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(StateFile)!);
        Write(StateFile, state.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        return backup;
    }

    public ClientRecord LoadRecord(string toolId)
    {
        if (LoadState()[toolId] is not JsonObject rec) return ClientRecord.None;
        var previous = (rec["previous"] as JsonObject ?? new JsonObject()).ToDictionary(kv => kv.Key, kv => (string?)kv.Value);
        var written = (rec["written"] as JsonObject ?? new JsonObject()).Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => (string)kv.Value!);
        return new ClientRecord(previous, written);
    }

    private JsonObject LoadState()
    {
        try
        {
            return File.Exists(StateFile) && JsonNode.Parse(File.ReadAllText(StateFile)) is JsonObject o ? o : new JsonObject();
        }
        catch (System.Text.Json.JsonException)
        {
            return new JsonObject();
        }
    }

    private string Backup(ClientTool tool, string file)
    {
        var dir = Path.Combine(BackupDirectory, tool.Id, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(dir);
        File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
        return dir;
    }

    private static bool IsRunning(ClientTool tool)
    {
        foreach (var name in tool.ProcessNames)
        {
            var found = Process.GetProcessesByName(name);
            foreach (var p in found) p.Dispose();
            if (found.Length > 0) return true;
        }
        return false;
    }

    /// <summary>The file's text ("" when it does not exist).</summary>
    private static (string Text, bool Existed) Read(string file)
        => File.Exists(file) ? (File.ReadAllText(file), true) : ("", false);

    /// <summary>Writes through a temporary file so a failure never leaves half a file; keeps a UTF-8 BOM if the old file had one.</summary>
    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var bom = File.Exists(file) && File.ReadAllBytes(file) is [0xEF, 0xBB, 0xBF, ..];
        var temp = file + ".solovix-tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(bom));
        File.Move(temp, file, overwrite: true);
    }
}
