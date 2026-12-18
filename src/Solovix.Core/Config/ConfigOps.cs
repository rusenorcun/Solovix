using System.Globalization;
using System.Text.Json.Serialization;
using Solovix.Core.Models;

namespace Solovix.Core.Config;

/// <summary>
/// One change to the settings. The CLI, the TUI and the GUI describe edits this way; the daemon
/// applies them (or, when it is not running, the CLI applies them to the files directly).
/// </summary>
public sealed record ConfigOp(
    string Op,
    string? Key = null,
    string? Value = null,
    string? Id = null,
    int? Port = null,
    string? Target = null,
    string? Name = null,
    EngineDocument? Engine = null,
    List<PinDocument>? Pins = null)
{
    public static class Ops
    {
        public const string Set = "set";
        public const string EngineUpsert = "engine.upsert";
        public const string EngineRemove = "engine.remove";
        public const string EngineEnable = "engine.enable";
        public const string EngineDisable = "engine.disable";
        public const string PinAdd = "pin.add";
        public const string PinRemove = "pin.remove";
        public const string PinEnable = "pin.enable";
        public const string PinDisable = "pin.disable";
        public const string PinsReplace = "pins.replace";
        public const string OriginAdd = "origin.add";
        public const string OriginRemove = "origin.remove";
        public const string IgnorePortAdd = "ignore_port.add";
        public const string IgnorePortRemove = "ignore_port.remove";
        public const string Reset = "reset";
    }

    public static ConfigOp Set(string key, string value) => new(Ops.Set, Key: key, Value: value);

    /// <param name="target">"host:port" or just "port" (host 127.0.0.1).</param>
    public static ConfigOp PinAdd(int port, string target, string? name) => new(Ops.PinAdd, Port: port, Target: target, Name: name);
}

public static class ConfigOps
{
    public static void Apply(AppSettings s, ConfigOp op)
    {
        switch (op.Op)
        {
            case ConfigOp.Ops.Set:
                ConfigKeys.Set(s, op.Key ?? throw Invalid("set needs a key"), op.Value ?? string.Empty);
                break;

            case ConfigOp.Ops.EngineUpsert:
            {
                var id = RequireEngineId(op.Id);
                var doc = op.Engine ?? throw Invalid("engine.upsert needs an engine");
                var errors = ConfigValidator.Validate(doc);
                if (errors.Count > 0) throw Invalid($"engine '{id}': {string.Join("; ", errors)}");
                var cfg = ConfigMapper.FromDocument(id, doc);
                var idx = s.ManualEngines.FindIndex(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) s.ManualEngines[idx] = cfg;
                else s.ManualEngines.Add(cfg);
                break;
            }

            case ConfigOp.Ops.EngineRemove:
                FindEngine(s, op.Id);
                s.ManualEngines.RemoveAll(e => string.Equals(e.Id, op.Id, StringComparison.OrdinalIgnoreCase));
                break;

            case ConfigOp.Ops.EngineEnable:
            case ConfigOp.Ops.EngineDisable:
                FindEngine(s, op.Id).Enabled = op.Op == ConfigOp.Ops.EngineEnable;
                break;

            case ConfigOp.Ops.PinAdd:
            {
                var port = RequirePort(op.Port, "pin port");
                var (host, targetPort) = ParseTarget(op.Target);
                if (port == s.Port) throw Invalid($"Port {port} is the gateway's own port.");
                var existing = s.PinnedListeners.FirstOrDefault(p => p.Port == port);
                if (existing is not null)
                {
                    existing.TargetHost = host;
                    existing.TargetPort = targetPort;
                    if (!string.IsNullOrWhiteSpace(op.Name)) existing.Name = op.Name.Trim();
                }
                else
                {
                    s.PinnedListeners.Add(new PinnedListenerConfig
                    {
                        Name = op.Name?.Trim() ?? string.Empty,
                        Port = port,
                        TargetHost = host,
                        TargetPort = targetPort,
                        Enabled = true
                    });
                }
                break;
            }

            case ConfigOp.Ops.PinRemove:
                FindPin(s, op.Port);
                s.PinnedListeners.RemoveAll(p => p.Port == op.Port);
                break;

            case ConfigOp.Ops.PinEnable:
            case ConfigOp.Ops.PinDisable:
                FindPin(s, op.Port).Enabled = op.Op == ConfigOp.Ops.PinEnable;
                break;

            case ConfigOp.Ops.PinsReplace:
            {
                var doc = new PinsDocument { Pins = op.Pins ?? [] };
                var errors = ConfigValidator.Validate(doc);
                if (errors.Count > 0) throw Invalid(string.Join("; ", errors));
                s.PinnedListeners = doc.Pins.Select(ConfigMapper.FromDocument).ToList();
                break;
            }

            case ConfigOp.Ops.OriginAdd:
            {
                var origin = NormalizeOrigin(op.Value ?? string.Empty);
                if (!s.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)) s.AllowedOrigins.Add(origin);
                break;
            }

            case ConfigOp.Ops.OriginRemove:
            {
                var origin = (op.Value ?? string.Empty).Trim().TrimEnd('/');
                if (s.AllowedOrigins.RemoveAll(o => string.Equals(o, origin, StringComparison.OrdinalIgnoreCase)) == 0)
                    throw NotFound($"Origin '{origin}' is not in the list.");
                break;
            }

            case ConfigOp.Ops.IgnorePortAdd:
            {
                var port = RequirePort(op.Port, "port");
                if (!s.IgnorePorts.Contains(port)) s.IgnorePorts.Add(port);
                break;
            }

            case ConfigOp.Ops.IgnorePortRemove:
                if (s.IgnorePorts.RemoveAll(p => p == op.Port) == 0) throw NotFound($"Port {op.Port} is not ignored.");
                break;

            case ConfigOp.Ops.Reset:
            {
                var d = new AppSettings();
                foreach (var key in ConfigKeys.All)
                {
                    var value = key.Get(d);
                    key.Set(s, value is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var str) ? str : value!.ToJsonString());
                }
                s.ManualEngines = [];
                s.PinnedListeners = [];
                break;
            }

            default:
                throw new ConfigOpException(ConfigOpException.InvalidOp, $"Unknown operation '{op.Op}'.");
        }
    }

    /// <summary>The ops that turn <paramref name="before"/> into <paramref name="after"/> (used by the GUI's forms).</summary>
    public static List<ConfigOp> Diff(AppSettings before, AppSettings after)
    {
        var ops = new List<ConfigOp>();
        foreach (var key in ConfigKeys.All)
        {
            var a = key.Get(before)?.ToJsonString();
            var bNode = key.Get(after);
            if (a == bNode?.ToJsonString()) continue;
            ops.Add(ConfigOp.Set(key.Name, bNode is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var str) ? str : bNode!.ToJsonString()));
        }

        var beforeDocs = ConfigMapper.ToDocuments(before);
        var afterDocs = ConfigMapper.ToDocuments(after);
        var afterIds = afterDocs.Engines.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, _) in beforeDocs.Engines.Where(e => !afterIds.Contains(e.Id)))
        {
            ops.Add(new ConfigOp(ConfigOp.Ops.EngineRemove, Id: id));
        }
        foreach (var (id, doc) in afterDocs.Engines)
        {
            var prev = beforeDocs.Engines.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
            if (prev.Doc is not null && ConfigFileStore.Serialize(prev.Doc) == ConfigFileStore.Serialize(doc)) continue;
            ops.Add(new ConfigOp(ConfigOp.Ops.EngineUpsert, Id: id, Engine: doc));
        }

        if (ConfigFileStore.Serialize(beforeDocs.Pins) != ConfigFileStore.Serialize(afterDocs.Pins))
        {
            ops.Add(new ConfigOp(ConfigOp.Ops.PinsReplace, Pins: afterDocs.Pins.Pins));
        }
        return ops;
    }

    public static string NormalizeOrigin(string origin)
    {
        var o = origin.Trim().TrimEnd('/');
        if (o == "*") return o;
        if (Uri.TryCreate(o, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            !string.IsNullOrEmpty(uri.Host) && uri.AbsolutePath == "/" && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment))
        {
            return o;
        }
        throw Invalid($"'{origin}' is not an origin like https://chat.example (or *).");
    }

    public static (string Host, int Port) ParseTarget(string? target)
    {
        var t = (target ?? string.Empty).Trim();
        if (t.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) t = t[7..];
        t = t.TrimEnd('/');
        var host = "127.0.0.1";
        var portText = t;
        var colon = t.LastIndexOf(':');
        if (colon >= 0)
        {
            host = t[..colon].Trim();
            portText = t[(colon + 1)..];
            if (host.Length == 0) host = "127.0.0.1";
        }
        if (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            throw Invalid($"'{target}' is not host:port (port 1-65535).");
        }
        return (host, port);
    }

    private static string RequireEngineId(string? id)
    {
        if (!ConfigPaths.IsValidEngineId(id))
            throw Invalid($"'{id}' is not a valid engine id (letters, digits, '-', '_', '.').");
        return id!;
    }

    private static int RequirePort(int? port, string what)
        => port is >= 1 and <= 65535 ? port.Value : throw Invalid($"{what} must be 1-65535.");

    private static ManualEngineConfig FindEngine(AppSettings s, string? id)
        => s.ManualEngines.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))
           ?? throw NotFound($"No engine with id '{id}'.");

    private static PinnedListenerConfig FindPin(AppSettings s, int? port)
        => s.PinnedListeners.FirstOrDefault(p => p.Port == port) ?? throw NotFound($"No pinned port {port}.");

    private static ConfigOpException Invalid(string message) => new(ConfigOpException.InvalidValue, message);
    private static ConfigOpException NotFound(string message) => new(ConfigOpException.NotFound, message);
}
