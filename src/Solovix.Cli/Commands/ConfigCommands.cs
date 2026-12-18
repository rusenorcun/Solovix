using System.CommandLine;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Solovix.Core.Config;
using Solovix.Core.Control;

namespace Solovix.Cli.Commands;

/// <summary>config path | keys | show | get | set | edit | validate | reset</summary>
public static class ConfigCommands
{
    public static Command Build(CliContext ctx)
    {
        var cmd = new Command("config", ctx.L("Ayar dosyalarını okur ve değiştirir.", "Read and change the config files."));

        cmd.With(new Command("path", ctx.L("Ayar klasörü ve dosyaları.", "The config folder and files.")).Does(ctx, (_, _) =>
        {
            var p = ctx.Paths;
            var data = new JsonObject
            {
                ["directory"] = p.DataDirectory, ["config"] = p.ConfigFile, ["pins"] = p.PinsFile, ["engines"] = p.EnginesDirectory,
                ["schema"] = p.SchemaDirectory, ["logs"] = p.LogsDirectory, ["run"] = p.RunDirectory
            };
            ctx.Result(data, () =>
            {
                if (ctx.Quiet) { ctx.Out.WriteLine(p.DataDirectory); return; }
                ctx.Out.WriteLine($"{"directory",-10} {p.DataDirectory}");
                ctx.Out.WriteLine($"{"config",-10} {p.ConfigFile}");
                ctx.Out.WriteLine($"{"pins",-10} {p.PinsFile}");
                ctx.Out.WriteLine($"{"engines",-10} {p.EnginesDirectory}");
                ctx.Out.WriteLine($"{"schema",-10} {p.SchemaDirectory}");
                ctx.Out.WriteLine($"{"logs",-10} {p.LogsDirectory}");
            });
            return Task.FromResult(ExitCodes.Ok);
        }));

        cmd.With(new Command("keys", ctx.L("`config get/set` ile kullanılabilecek anahtarlar.", "Keys usable with `config get/set`.")).Does(ctx, (_, _) =>
        {
            var keys = new JsonArray(ConfigKeys.All.Select(k => (JsonNode)new JsonObject
            {
                ["key"] = k.Name, ["kind"] = ConfigKeys.EnumValue(k.Kind), ["values"] = CliJson.Node(k.Values), ["description"] = k.Description
            }).ToArray());
            ctx.Result(keys, () => Table.Write(ctx, ["KEY", "KIND", "VALUES"],
                ConfigKeys.All.Select(k => (IReadOnlyList<string>)[k.Name, ConfigKeys.EnumValue(k.Kind), k.Values is null ? "" : string.Join(" | ", k.Values)])));
            return Task.FromResult(ExitCodes.Ok);
        }));

        var showFile = FileArg(ctx);
        cmd.With(new Command("show", ctx.L("Ayarları (ya da tek dosyayı: config | pins | <motor-id>) gösterir.", "Show the settings (or one file: config | pins | <engine-id>).")).With(showFile).Does(ctx, async (pr, ct) =>
        {
            var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
            var which = pr.GetValue(showFile);
            if (string.IsNullOrWhiteSpace(which))
            {
                ctx.Result(view, () =>
                {
                    ctx.Out.WriteLine(ctx.Bold("config.json"));
                    ctx.Out.Write(ConfigFileStore.Serialize(view.Config));
                    ctx.Out.WriteLine(ctx.Bold("pins.json"));
                    ctx.Out.Write(ConfigFileStore.Serialize(view.Pins));
                    foreach (var (id, doc) in view.Engines)
                    {
                        ctx.Out.WriteLine(ctx.Bold($"engines\\{id}.json"));
                        ctx.Out.Write(ConfigFileStore.Serialize(doc));
                    }
                    PrintErrors(ctx, view.Errors);
                });
                return ExitCodes.Ok;
            }
            var (_, doc2) = Resolve(ctx, view, which);
            ctx.Result(doc2, () => ctx.Out.Write(ConfigFileStore.Serialize(doc2)));
            return ExitCodes.Ok;
        }));

        var getKey = new Argument<string?>("key") { Description = ctx.L("Noktalı anahtar (ör. queue.policy); boşsa hepsi", "Dotted key (e.g. queue.policy); empty for all"), Arity = ArgumentArity.ZeroOrOne };
        cmd.With(new Command("get", ctx.L("Bir ayarın değerini yazar.", "Print a setting's value.")).With(getKey).Does(ctx, async (pr, ct) =>
        {
            var settings = (await ConfigAccess.ReadAsync(ctx, ct)).View.ToSettings();
            var key = pr.GetValue(getKey);
            if (string.IsNullOrWhiteSpace(key))
            {
                var all = new JsonObject();
                foreach (var k in ConfigKeys.All) all[k.Name] = k.Get(settings)?.DeepClone();
                ctx.Result(all, () => Table.Write(ctx, ["KEY", "VALUE"], ConfigKeys.All.Select(k => (IReadOnlyList<string>)[k.Name, Plain(k.Get(settings))])));
                return ExitCodes.Ok;
            }
            var value = ConfigKeys.Get(settings, key);
            ctx.Result(new JsonObject { ["key"] = ConfigKeys.Require(key).Name, ["value"] = CliJson.Node(value) }, () => ctx.Out.WriteLine(Plain(value)));
            return ExitCodes.Ok;
        }));

        var setKey = new Argument<string>("key") { Description = ctx.L("Noktalı anahtar (solovix config keys)", "Dotted key (solovix config keys)") };
        var setValue = new Argument<string>("value") { Description = ctx.L("Yeni değer; listeler için JSON dizi ya da virgüllü liste", "New value; lists as a JSON array or comma list") };
        cmd.With(new Command("set", ctx.L("Bir ayarı değiştirir (doğrulanır, çalışan daemon'a hemen uygulanır).", "Change a setting (validated, applied to a running daemon at once).")).With(setKey, setValue).Does(ctx, async (pr, ct) =>
        {
            var key = ConfigKeys.Require(pr.GetValue(setKey)!).Name;
            var r = await ConfigAccess.ApplyAsync(ctx, [ConfigOp.Set(key, pr.GetValue(setValue)!)], ct);
            var value = ConfigKeys.Get(r.Result.Settings.ToSettings(), key);
            ctx.Result(new JsonObject { ["ok"] = true, ["key"] = key, ["value"] = CliJson.Node(value), ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online) },
                () => ctx.Info(ctx.Green("✓ ") + $"{key} = {Plain(value)}" + (r.Result.Changed ? "" : ctx.Dim(ctx.L(" (değişiklik yok)", " (no change)")))));
            return ExitCodes.Ok;
        }));

        var editFile = FileArg(ctx);
        cmd.With(new Command("edit", ctx.L("Dosyayı düzenleyicide açar ($EDITOR, yoksa Notepad), sonra doğrular.", "Open a file in an editor ($EDITOR, else Notepad), then validate.")).With(editFile).Does(ctx, async (pr, ct) =>
        {
            var view = (await ConfigAccess.ReadAsync(ctx, ct)).View;
            var (path, _) = Resolve(ctx, view, pr.GetValue(editFile) ?? "config");
            if (!File.Exists(path)) await ConfigAccess.ApplyAsync(ctx, [], ct);
            var editor = Environment.GetEnvironmentVariable("VISUAL") ?? Environment.GetEnvironmentVariable("EDITOR") ?? "notepad.exe";
            using (var p = Process.Start(new ProcessStartInfo(editor) { ArgumentList = { path }, UseShellExecute = false }))
            {
                if (p is null) throw new CliException(ExitCodes.Error, "editor_failed", ctx.L($"Düzenleyici açılamadı: {editor}", $"Could not open the editor: {editor}"));
                await p.WaitForExitAsync(ct);
            }
            return await ValidateAsync(ctx, ct);
        }));

        cmd.With(new Command("validate", ctx.L("Dosyaları şemaya göre denetler (hata varsa çıkış kodu 6).", "Check the files against the schema (exit code 6 on errors).")).Does(ctx, (_, ct) => ValidateAsync(ctx, ct)));

        var yes = new Option<bool>("--yes", "-y") { Description = ctx.L("Onay sorma.", "Do not ask.") };
        cmd.With(new Command("reset", ctx.L("Tüm ayarları varsayılana döndürür (motorlar ve sabit portlar silinir).", "Reset every setting to its default (engines and pinned ports are removed).")).With(yes).Does(ctx, async (pr, ct) =>
        {
            if (!ctx.Confirm(pr.GetValue(yes), ctx.L("Tüm ayarlar varsayılana dönsün mü?", "Reset all settings to defaults?"))) return ExitCodes.Error;
            var r = await ConfigAccess.ApplyAsync(ctx, [new ConfigOp(ConfigOp.Ops.Reset)], ct);
            ctx.Result(new JsonObject { ["ok"] = true, ["changed"] = r.Result.Changed, ["daemon"] = ConfigAccess.DaemonState(r.Online) },
                () => ctx.Info(ctx.Green("✓ ") + ctx.L("Ayarlar varsayılan değerlere sıfırlandı.", "Settings were reset to defaults.")));
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    private static Argument<string?> FileArg(CliContext ctx) => new("file")
    {
        Description = ctx.L("config | pins | <motor-id>", "config | pins | <engine-id>"),
        Arity = ArgumentArity.ZeroOrOne
    };

    private static (string Path, object Doc) Resolve(CliContext ctx, ConfigView view, string which)
    {
        if (which.Equals("config", StringComparison.OrdinalIgnoreCase)) return (ctx.Paths.ConfigFile, view.Config);
        if (which.Equals("pins", StringComparison.OrdinalIgnoreCase)) return (ctx.Paths.PinsFile, view.Pins);
        if (view.Engines.TryGetValue(which, out var engine)) return (ctx.Paths.EngineFile(which), engine);
        throw new CliException(ExitCodes.NotFound, "not_found",
            ctx.L($"'{which}' bulunamadı (config, pins ya da motor id).", $"'{which}' not found (config, pins or an engine id)."));
    }

    private static async Task<int> ValidateAsync(CliContext ctx, CancellationToken ct)
    {
        IReadOnlyList<ConfigErrorDto> errors;
        using (var client = ctx.CreateClient())
        {
            errors = await client.PingAsync(ct)
                ? (await client.ReloadConfigAsync(ct)).Errors
                : new ConfigFileStore(ctx.Paths).Load().Errors.Select(e => new ConfigErrorDto(e.File, e.Message)).ToList();
        }
        var ok = errors.Count == 0;
        ctx.Result(new JsonObject { ["ok"] = ok, ["errors"] = CliJson.Node(errors) }, () =>
        {
            if (ok) ctx.Info(ctx.Green("✓ ") + ctx.L("Yapılandırma dosyaları geçerli.", "Configuration files are valid."));
            else PrintErrors(ctx, errors);
        });
        return ok ? ExitCodes.Ok : ExitCodes.ConfigInvalid;
    }

    private static void PrintErrors(CliContext ctx, IReadOnlyList<ConfigErrorDto> errors)
    {
        if (errors.Count == 0) return;
        ctx.Err.WriteLine(ctx.Red(ctx.L("Geçersiz dosyalar (son geçerli hali kullanılıyor):", "Invalid files (the last good version is in use):")));
        foreach (var e in errors) ctx.Err.WriteLine($"  {e.File}: {e.Message}");
    }

    /// <summary>Strings without quotes, everything else as compact JSON.</summary>
    public static string Plain(JsonNode? value)
        => value is null ? "null" : value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
}
