using System.Text.Json.Nodes;
using System.CommandLine;
using System.Diagnostics;
using System.Reflection;
using Solovix.Core.Control;

namespace Solovix.Cli.Commands;

/// <summary>monitor | ui | skill | completion | version | __complete (hidden)</summary>
public static class OtherCommands
{
    public const string SkillResource = "Solovix.Cli.SKILL.md";

    public static string Version
        => typeof(OtherCommands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
           ?? typeof(OtherCommands).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    public static IEnumerable<Command> Build(CliContext ctx, RootCommand root)
    {
        yield return Monitor(ctx);
        yield return Ui(ctx);
        yield return Skill(ctx);
        yield return Completion(ctx);
        yield return new Command("version", ctx.L("Sürümü yazar.", "Print the version.")).Does(ctx, (_, _) =>
        {
            ctx.Result(new JsonObject { ["version"] = Version }, () => ctx.Out.WriteLine($"solovix {Version}"));
            return Task.FromResult(ExitCodes.Ok);
        });
        yield return Complete(ctx, root);
    }

    private static Command Monitor(CliContext ctx)
    {
        var interval = new Option<double>("--interval") { Description = ctx.L("Yenileme aralığı, saniye", "Refresh interval in seconds"), DefaultValueFactory = _ => 2 };
        return new Command("monitor", ctx.L("Canlı, salt okunur durum ekranı (Ctrl+C ile çık).", "Live read-only status view (Ctrl+C to stop).")).With(interval).Does(ctx, async (pr, ct) =>
        {
            if (!ctx.IsTty || ctx.Json) return await ServiceCommands.StatusAsync(ctx, ct);
            using var client = await Daemon.RequireAsync(ctx, ct);
            var delay = TimeSpan.FromSeconds(Math.Clamp(pr.GetValue(interval), 0.5, 60));
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var st = await client.GetStatusAsync(ct);
                    ctx.Out.Write("\u001b[H\u001b[2J");
                    ServiceCommands.PrintStatus(ctx, st);
                    ctx.Out.WriteLine(ctx.Dim(ctx.L($"{DateTime.Now:HH:mm:ss} · Ctrl+C ile çık", $"{DateTime.Now:HH:mm:ss} · Ctrl+C to stop")));
                    await Task.Delay(delay, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            return ExitCodes.Ok;
        });
    }

    private static Command Ui(CliContext ctx)
        => new Command("ui", ctx.L("Masaüstü uygulamasını açar (kuruluysa).", "Open the desktop app (if installed).")).Does(ctx, (_, _) =>
        {
            var exe = SolovixLayout.Find(SolovixLayout.GuiExeName, ctx.BinDirectory);
            if (exe is null)
            {
                throw new CliException(ExitCodes.NotFound, "not_found",
                    ctx.L("Masaüstü uygulaması bulunamadı (yalnızca terminal kurulumu olabilir).", "The desktop app was not found (this may be a terminal-only install)."));
            }
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true })?.Dispose();
            ctx.Result(new JsonObject { ["ok"] = true, ["exe"] = exe }, () => ctx.Info(ctx.Green("✓ ") + exe));
            return Task.FromResult(ExitCodes.Ok);
        });

    // skill

    public static string SkillText()
    {
        using var s = typeof(OtherCommands).Assembly.GetManifestResourceStream(SkillResource)
                      ?? throw new InvalidOperationException("SKILL.md resource missing.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>Where `skill install --target x` writes, relative to the user's home folder.</summary>
    public static string SkillTarget(CliContext ctx, string target) => target switch
    {
        "claude" => Path.Combine(ctx.HomeDirectory, ".claude", "skills", "solovix", "SKILL.md"),
        "codex" => Path.Combine(ctx.HomeDirectory, ".codex", "skills", "solovix", "SKILL.md"),
        "opencode" => Path.Combine(ctx.HomeDirectory, ".config", "opencode", "skill", "solovix", "SKILL.md"),
        _ => throw new CliException(ExitCodes.Usage, "usage", "target: claude | codex | opencode")
    };

    private static Command Skill(CliContext ctx)
    {
        var cmd = new Command("skill", ctx.L("Yapay zekâ ajanları için Solovix becerisi (SKILL.md).", "The Solovix skill for AI agents (SKILL.md)."));
        cmd.With(new Command("show", ctx.L("SKILL.md içeriğini yazar.", "Print SKILL.md.")).Does(ctx, (_, _) =>
        {
            var text = SkillText();
            ctx.Result(new JsonObject { ["content"] = text }, () => ctx.Out.Write(text));
            return Task.FromResult(ExitCodes.Ok);
        }));

        var pathTarget = TargetOption(ctx, required: false);
        cmd.With(new Command("path", ctx.L("Kurulacağı yer.", "Where it is installed.")).With(pathTarget).Does(ctx, (pr, _) =>
        {
            var paths = (pr.GetValue(pathTarget) is { } t ? [t] : new[] { "claude", "codex", "opencode" })
                .Select(t => (Target: t, Path: SkillTarget(ctx, t), Installed: File.Exists(SkillTarget(ctx, t)))).ToList();
            var json = new JsonArray(paths.Select(p => (JsonNode)new JsonObject { ["target"] = p.Target, ["path"] = p.Path, ["installed"] = p.Installed }).ToArray());
            ctx.Result(json, () => Table.Write(ctx, ["TARGET", "INSTALLED", "PATH"],
                paths.Select(p => (IReadOnlyList<string>)[p.Target, p.Installed ? ctx.L("evet", "yes") : "-", p.Path])));
            return Task.FromResult(ExitCodes.Ok);
        }));

        var installTarget = TargetOption(ctx, required: true);
        cmd.With(new Command("install", ctx.L("SKILL.md'yi ajanın beceri klasörüne kopyalar.", "Copy SKILL.md into the agent's skills folder.")).With(installTarget).Does(ctx, (pr, _) =>
        {
            var path = SkillTarget(ctx, pr.GetValue(installTarget)!);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, SkillText());
            ctx.Result(new JsonObject { ["ok"] = true, ["path"] = path }, () => ctx.Info(ctx.Green("✓ ") + path));
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    private static Option<string?> TargetOption(CliContext ctx, bool required)
    {
        var o = new Option<string?>("--target") { Description = "claude | codex | opencode", Required = required };
        o.AcceptOnlyFromAmong("claude", "codex", "opencode");
        return o;
    }

    // completion

    public const string PowerShellCompletion = """
        # Solovix tab completion. Add to $PROFILE:  solovix completion powershell | Out-String | Invoke-Expression
        Register-ArgumentCompleter -Native -CommandName solovix, solovix.exe -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $line = $commandAst.ToString()
            $pos = $cursorPosition - $commandAst.Extent.StartOffset
            solovix __complete --position $pos -- $line 2>$null | ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
            }
        }
        """;

    private static Command Completion(CliContext ctx)
    {
        var cmd = new Command("completion", ctx.L("Kabuk için sekme tamamlama betiği.", "Tab completion script for a shell."));
        cmd.With(new Command("powershell", ctx.L("PowerShell betiği ($PROFILE'a ekleyin).", "PowerShell script (add it to $PROFILE).")).Does(ctx, (_, _) =>
        {
            ctx.Out.WriteLine(PowerShellCompletion);
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    /// <summary>Hidden: `solovix __complete --position N -- "solovix models un"` prints one completion per line.</summary>
    private static Command Complete(CliContext ctx, RootCommand root)
    {
        var position = new Option<int?>("--position");
        var line = new Argument<string[]>("line") { Arity = ArgumentArity.ZeroOrMore };
        var cmd = new Command("__complete") { Hidden = true };
        return cmd.With(position, line).Does(ctx, (pr, _) =>
        {
            foreach (var c in Completions(root, string.Join(' ', pr.GetValue(line) ?? []), pr.GetValue(position))) ctx.Out.WriteLine(c);
            return Task.FromResult(ExitCodes.Ok);
        });
    }

    public static IEnumerable<string> Completions(RootCommand root, string line, int? position)
    {
        var text = position is { } p && p >= 0 && p < line.Length ? line[..p] : line;
        // Drop the program name; System.CommandLine parses the arguments only.
        var trimmed = text.TrimStart();
        var space = trimmed.IndexOf(' ');
        var args = space < 0 ? "" : trimmed[(space + 1)..];
        var pr = root.Parse(args);
        return pr.GetCompletions(args.Length).Select(c => c.Label).Where(l => !l.StartsWith("__", StringComparison.Ordinal)).Distinct();
    }
}
