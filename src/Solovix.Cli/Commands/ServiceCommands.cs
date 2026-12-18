using System.Text.Json.Nodes;
using System.CommandLine;
using System.Diagnostics;
using Solovix.Core.Config;
using Solovix.Core.Control;
using Solovix.Core.Gateway;

namespace Solovix.Cli.Commands;

/// <summary>start, stop, restart, status, daemon, autostart, path, doctor.</summary>
public static class ServiceCommands
{
    public static IEnumerable<Command> Build(CliContext ctx)
    {
        yield return new Command("start", ctx.L("Arka plan servisini (daemon) başlatır ve hazır olmasını bekler.", "Start the background daemon and wait until it answers."))
            .Does(ctx, async (_, ct) => await StartAsync(ctx, ct));

        var force = new Option<bool>("--force") { Description = ctx.L("Yanıt vermezse daemon.json'daki PID'i sonlandır.", "Kill the pid in daemon.json if it does not answer.") };
        yield return new Command("stop", ctx.L("Daemon'u düzgünce durdurur (başlattığı motorları geri alır).", "Stop the daemon gracefully (restores engines it started)."))
            .With(force)
            .Does(ctx, async (pr, ct) => await StopAsync(ctx, pr.GetValue(force), ct));

        yield return new Command("restart", ctx.L("Daemon'u durdurup yeniden başlatır.", "Stop and start the daemon."))
            .Does(ctx, async (_, ct) =>
            {
                var wasJson = ctx.Json;
                ctx.Json = false;
                var quiet = ctx.Quiet;
                ctx.Quiet = true;
                try
                {
                    var stop = await StopAsync(ctx, false, ct);
                    if (stop is not (ExitCodes.Ok or ExitCodes.DaemonNotRunning)) return stop;
                }
                finally
                {
                    ctx.Json = wasJson;
                    ctx.Quiet = quiet;
                }
                return await StartAsync(ctx, ct);
            });

        yield return new Command("status", ctx.L("Gateway, kuyruk, yüklü modeller, motorlar ve sabit portlar.", "Gateway, queue, loaded models, engines and pinned ports."))
            .Does(ctx, async (_, ct) => await StatusAsync(ctx, ct));

        var background = new Option<bool>("--background") { Description = ctx.L("Pencere olmadan ayrı süreçte başlat ve çık.", "Start detached without a window, then return.") };
        yield return new Command("daemon", ctx.L("Daemon'u bu konsolda çalıştırır (Ctrl+C ile durur).", "Run the daemon in this console (Ctrl+C stops it)."))
            .With(background)
            .Does(ctx, async (pr, ct) => pr.GetValue(background) ? await StartAsync(ctx, ct) : await RunForegroundAsync(ctx, ct));

        yield return BuildAutostart(ctx);
        yield return BuildPath(ctx);

        yield return new Command("doctor", ctx.L("Kurulumu ve çalışma durumunu denetler.", "Check the installation and runtime state."))
            .Does(ctx, async (_, ct) => await DoctorAsync(ctx, ct));
    }

    public static async Task<int> StartAsync(CliContext ctx, CancellationToken ct)
    {
        var r = await Daemon.StartAsync(ctx, ct);
        if (!r.Ok) throw new CliException(ExitCodes.Error, "start_failed", r.Error ?? "start failed");
        using var client = ctx.CreateClient();
        var st = await client.GetStatusAsync(ct);
        ctx.Result(new JsonObject { ["ok"] = true, ["already_running"] = r.AlreadyRunning, ["pid"] = st.Daemon.Pid, ["pipe"] = st.Daemon.Pipe, ["gateway"] = CliJson.Node(st.Gateway) },
            () =>
            {
                ctx.Info(r.AlreadyRunning
                    ? ctx.L($"Solovix zaten çalışıyor (pid {st.Daemon.Pid}).", $"Solovix is already running (pid {st.Daemon.Pid}).")
                    : ctx.Green(ctx.L($"Solovix başlatıldı (pid {st.Daemon.Pid}).", $"Solovix started (pid {st.Daemon.Pid}).")));
                ctx.Info(st.Gateway.Running
                    ? $"Gateway: {st.Gateway.Url}"
                    : ctx.Yellow(ctx.L($"Gateway dinlemiyor: {st.Gateway.Error}", $"Gateway is not listening: {st.Gateway.Error}")));
            });
        return ExitCodes.Ok;
    }

    public static async Task<int> StopAsync(CliContext ctx, bool force, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct))
        {
            await client.ShutdownAsync(ct);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline && await client.PingAsync(ct)) await Task.Delay(200, ct);
            if (!await client.PingAsync(ct))
            {
                ctx.Result(new JsonObject { ["ok"] = true, ["stopped"] = true, ["forced"] = false }, () => ctx.Info(ctx.L("Solovix durduruldu.", "Solovix stopped.")));
                return ExitCodes.Ok;
            }
        }

        var info = DaemonInfo.Read(ctx.Paths.DaemonInfoFile);
        if (force && info is not null && info.IsProcessAlive())
        {
            using var p = Process.GetProcessById(info.Pid);
            p.Kill();
            p.WaitForExit(5000);
            try { File.Delete(ctx.Paths.DaemonInfoFile); } catch (IOException) { }
            ctx.Result(new JsonObject { ["ok"] = true, ["stopped"] = true, ["forced"] = true, ["pid"] = info.Pid },
                () => ctx.Info(ctx.Yellow(ctx.L($"Daemon (pid {info.Pid}) zorla sonlandırıldı.", $"Daemon (pid {info.Pid}) was killed."))));
            return ExitCodes.Ok;
        }
        if (info is not null && info.IsProcessAlive())
        {
            throw new CliException(ExitCodes.Error, "not_responding",
                ctx.L($"Daemon (pid {info.Pid}) yanıt vermiyor.", $"The daemon (pid {info.Pid}) does not answer."),
                "solovix stop --force");
        }
        throw Daemon.NotRunning(ctx);
    }

    public static async Task<int> StatusAsync(CliContext ctx, CancellationToken ct)
    {
        using var client = ctx.CreateClient();
        if (!await client.PingAsync(ct))
        {
            var error = Daemon.NotRunning(ctx);
            if (ctx.Json)
            {
                ctx.WriteJson(new JsonObject
                {
                    ["ok"] = false,
                    ["exit_code"] = ExitCodes.DaemonNotRunning,
                    ["daemon"] = error.Code == "daemon_unreachable" ? "unreachable" : "stopped",
                    ["config_dir"] = ctx.Paths.DataDirectory,
                    ["error"] = new JsonObject { ["code"] = error.Code, ["message"] = error.Message, ["hint"] = error.Hint }
                });
                return ExitCodes.DaemonNotRunning;
            }
            throw error;
        }

        var st = await client.GetStatusAsync(ct);
        ctx.Result(st, () => PrintStatus(ctx, st));
        return st.ConfigErrors.Count > 0 ? ExitCodes.ConfigInvalid : ExitCodes.Ok;
    }

    public static void PrintStatus(CliContext ctx, StatusDto st)
    {
        var o = ctx.Out;
        o.WriteLine($"{ctx.Bold("Solovix")} v{st.Daemon.Version}  ·  daemon pid {st.Daemon.Pid}");
        o.WriteLine($"Gateway      {(st.Gateway.Running ? ctx.Green(st.Gateway.Url) : ctx.Red(ctx.L("dinlemiyor", "not listening") + (st.Gateway.Error is null ? "" : $" ({st.Gateway.Error})")))}");
        o.WriteLine($"{ctx.L("Oyun Modu", "Gaming Mode"),-12} {Fmt.Bool(ctx, st.GamingMode)}");
        o.WriteLine($"{ctx.L("Kuyruk", "Queue"),-12} {st.QueuePolicy} · {ctx.L("boşaltma", "eviction")} {st.EvictionPolicy} · safe parking {Fmt.Bool(ctx, st.SafeParking)}");
        var m = st.Memory;
        o.WriteLine($"VRAM         {(m.HasGpu ? $"{Fmt.Mb(m.UsedVramMb)} / {Fmt.Mb(m.TotalVramMb)} ({m.Gpu})" : "-")}");
        o.WriteLine($"RAM          {Fmt.Mb(m.TotalRamMb - m.AvailableRamMb)} / {Fmt.Mb(m.TotalRamMb)}");
        if (st.Active is not null) o.WriteLine($"{ctx.L("Aktif", "Active"),-12} #{st.Active.ReqId} {st.Active.Model} ({st.Active.Engine})");
        o.WriteLine($"{ctx.L("Bekleyen", "Waiting"),-12} {st.Queue.Count}");
        o.WriteLine();
        o.WriteLine(ctx.Bold(ctx.L("Yüklü modeller", "Loaded models")));
        Table.Write(ctx, ["MODEL", "ENGINE", "PORT", "WHERE", "VRAM"],
            st.Loaded.Select(l => (IReadOnlyList<string>)[l.Model, l.Engine, l.Port.ToString(), Fmt.Where(l.Residency), Fmt.Mb(l.VramMb)]));
        o.WriteLine();
        o.WriteLine(ctx.Bold(ctx.L("Motorlar", "Engines")));
        Table.Write(ctx, ["ENGINE", "ADDRESS", "STATE", "MODELS"],
            st.Backends.Select(b => (IReadOnlyList<string>)[b.Engine, $"{b.Host}:{b.Port}", Fmt.Online(ctx, b.Online), b.Models.Count.ToString()]));
        if (st.Pins.Count > 0)
        {
            o.WriteLine();
            o.WriteLine(ctx.Bold(ctx.L("Sabit portlar", "Pinned ports")));
            Table.Write(ctx, ["PORT", "TARGET", "STATE"], st.Pins.Select(p => (IReadOnlyList<string>)[p.Port.ToString(), p.Target,
                !p.Enabled ? ctx.Dim(ctx.L("kapalı", "disabled")) : p.Listening ? ctx.Green(ctx.L("dinliyor", "listening")) : ctx.Red(p.Error ?? ctx.L("dinlemiyor", "not listening"))]));
        }
        foreach (var e in st.ConfigErrors)
        {
            ctx.Err.WriteLine(ctx.Red(ctx.L("geçersiz ayar dosyası: ", "invalid config file: ")) + $"{e.File}: {e.Message}");
        }
    }

    private static async Task<int> RunForegroundAsync(CliContext ctx, CancellationToken ct)
    {
        var host = DaemonHost.TryAcquire(new DaemonHostOptions
        {
            Paths = ctx.Paths,
            PipeName = ctx.PipeName,
            MutexName = ControlPipe.MutexNameFor(ctx.PipeName),
            ExePath = Environment.ProcessPath
        });
        if (host is null)
        {
            throw new CliException(ExitCodes.Error, "already_running", ctx.L("Bu kullanıcı için bir Solovix daemon zaten çalışıyor.", "A Solovix daemon is already running for this user."), "solovix status");
        }
        await using (host)
        {
            await host.StartAsync(ct);
            ctx.Info(ctx.L($"Solovix daemon çalışıyor (pid {Environment.ProcessId}). Durdurmak için Ctrl+C.", $"Solovix daemon running (pid {Environment.ProcessId}). Ctrl+C to stop."));
            ctx.Info(host.Runtime.Gateway.IsRunning ? $"Gateway: http://{host.Runtime.Gateway.BoundHost}:{host.Runtime.Gateway.BoundPort}/v1" : ctx.Yellow($"Gateway: {host.GatewayError}"));
            try
            {
                await host.WaitForShutdownAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
            }
            await host.StopAsync();
        }
        ctx.Info(ctx.L("Durduruldu.", "Stopped."));
        return ExitCodes.Ok;
    }

    private static Command BuildAutostart(CliContext ctx)
    {
        var cmd = new Command("autostart", ctx.L("Solovix'i Windows açılınca başlatır.", "Start Solovix with Windows."));
        var daemonOnly = new Option<bool>("--daemon") { Description = ctx.L("Arayüz kurulu olsa da yalnızca daemon'u başlat.", "Start only the daemon even when the GUI is installed.") };
        var signInOnly = new Option<bool>("--sign-in-only") { Description = ctx.L("Yalnızca oturum açınca başlat; yönetici izni istemez.", "Start only at sign-in; needs no administrator permission.") };

        cmd.With(new Command("on", ctx.L("Açar: oturum açılmadan daemon, oturum açınca arayüz.", "Turn on: the daemon before sign-in, the GUI at sign-in.")).With(daemonOnly, signInOnly).Does(ctx, (pr, _) =>
        {
            var reg = new AutostartRegistration(ctx.RunKey);
            var gui = SolovixLayout.Find(SolovixLayout.GuiExeName, ctx.BinDirectory);
            var daemonExe = SolovixLayout.Find(SolovixLayout.DaemonExeName, ctx.BinDirectory) ?? Path.Combine(ctx.BinDirectory, SolovixLayout.DaemonExeName);
            var command = gui is not null && !pr.GetValue(daemonOnly) ? AutostartRegistration.GuiCommand(gui) : AutostartRegistration.DaemonCommand(daemonExe);
            reg.Enable(command);

            var boot = new BootStartRegistration(ctx.Tasks);
            string? bootError = null;
            try
            {
                if (pr.GetValue(signInOnly)) boot.Disable();
                else boot.Enable(daemonExe);
            }
            catch (Exception ex)
            {
                bootError = ex.Message;
            }
            var beforeSignIn = !pr.GetValue(signInOnly) && bootError is null;

            ctx.Result(new JsonObject { ["ok"] = true, ["enabled"] = true, ["command"] = command, ["before_sign_in"] = beforeSignIn, ["error"] = bootError }, () =>
            {
                ctx.Info(ctx.L($"Otomatik başlatma etkinleştirildi: {command}", $"Autostart enabled: {command}"));
                if (bootError is not null)
                    ctx.Err.WriteLine(ctx.Yellow(ctx.L($"Oturum açılmadan başlatma yapılandırılamadı: {bootError}", $"Failed to configure start before sign-in: {bootError}")));
            });
            return Task.FromResult(ExitCodes.Ok);
        }));
        cmd.With(new Command("off", ctx.L("Kapatır.", "Turn off.")).Does(ctx, (_, _) =>
        {
            new AutostartRegistration(ctx.RunKey).Disable();
            string? bootError = null;
            try { new BootStartRegistration(ctx.Tasks).Disable(); }
            catch (Exception ex) { bootError = ex.Message; }
            ctx.Result(new JsonObject { ["ok"] = bootError is null, ["enabled"] = false, ["error"] = bootError }, () =>
            {
                ctx.Info(ctx.L("Otomatik başlatma devre dışı bırakıldı.", "Autostart disabled."));
                if (bootError is not null)
                    ctx.Err.WriteLine(ctx.Yellow(ctx.L($"Oturum açılmadan başlatma kaldırılamadı: {bootError}", $"Failed to remove start before sign-in: {bootError}")));
            });
            return Task.FromResult(bootError is null ? ExitCodes.Ok : ExitCodes.Error);
        }));
        cmd.With(new Command("status", ctx.L("Durumu gösterir.", "Show the state.")).Does(ctx, (_, _) =>
        {
            var reg = new AutostartRegistration(ctx.RunKey);
            var boot = new BootStartRegistration(ctx.Tasks).DaemonPath;
            ctx.Result(new JsonObject { ["enabled"] = reg.IsEnabled, ["command"] = reg.Command, ["before_sign_in"] = boot is not null, ["boot_daemon"] = boot }, () =>
            {
                ctx.Out.WriteLine(reg.IsEnabled ? ctx.L($"oturum açınca: {reg.Command}", $"at sign-in: {reg.Command}") : ctx.L("oturum açınca: kapalı", "at sign-in: off"));
                ctx.Out.WriteLine(boot is not null ? ctx.L($"oturum açılmadan: {boot}", $"before sign-in: {boot}") : ctx.L("oturum açılmadan: kapalı", "before sign-in: off"));
            });
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    private static Command BuildPath(CliContext ctx)
    {
        var cmd = new Command("path", ctx.L("`solovix` komutunu kullanıcı PATH'ine ekler/çıkarır.", "Add/remove `solovix` in the user PATH."));
        cmd.With(new Command("add", ctx.L("PATH'e ekler.", "Add to PATH.")).Does(ctx, (_, _) =>
        {
            var changed = new PathRegistration(ctx.UserPath).Add(ctx.BinDirectory);
            ctx.Result(new JsonObject { ["ok"] = true, ["changed"] = changed, ["registered"] = true, ["directory"] = ctx.BinDirectory },
                () => ctx.Info(changed
                    ? ctx.L($"{ctx.BinDirectory} PATH'e eklendi. Değişiklik yalnızca yeni açılan terminallerde geçerlidir.", $"{ctx.BinDirectory} was added to PATH. The change applies only to newly opened terminals.")
                    : ctx.L("PATH'te zaten kayıtlı.", "Already registered in PATH.")));
            return Task.FromResult(ExitCodes.Ok);
        }));
        cmd.With(new Command("remove", ctx.L("PATH'ten çıkarır.", "Remove from PATH.")).Does(ctx, (_, _) =>
        {
            var changed = new PathRegistration(ctx.UserPath).Remove(ctx.BinDirectory);
            ctx.Result(new JsonObject { ["ok"] = true, ["changed"] = changed, ["registered"] = false, ["directory"] = ctx.BinDirectory },
                () => ctx.Info(changed ? ctx.L("PATH'ten kaldırıldı.", "Removed from PATH.") : ctx.L("PATH'te kayıtlı değil.", "Not registered in PATH.")));
            return Task.FromResult(ExitCodes.Ok);
        }));
        cmd.With(new Command("status", ctx.L("Durumu gösterir.", "Show the state.")).Does(ctx, (_, _) =>
        {
            var on = new PathRegistration(ctx.UserPath).IsRegistered(ctx.BinDirectory);
            ctx.Result(new JsonObject { ["registered"] = on, ["directory"] = ctx.BinDirectory },
                () => ctx.Out.WriteLine(on ? ctx.L($"PATH'te: {ctx.BinDirectory}", $"In PATH: {ctx.BinDirectory}") : ctx.L($"PATH'te değil ({ctx.BinDirectory})", $"Not in PATH ({ctx.BinDirectory})")));
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    public sealed record Check(string Name, string State, string Detail);

    private static async Task<int> DoctorAsync(CliContext ctx, CancellationToken ct)
    {
        var checks = new List<Check>();
        void Add(string name, string state, string detail) => checks.Add(new Check(name, state, detail));

        Add("version", "ok", $"solovix {SolovixGatewayServer.Version}, .NET {Environment.Version}");
        Add("config_dir", Directory.Exists(ctx.Paths.DataDirectory) ? "ok" : "warn", ctx.Paths.DataDirectory);

        var load = new ConfigFileStore(ctx.Paths).Load();
        Add("config_files", load.Errors.Count == 0 ? "ok" : "fail",
            load.Errors.Count == 0 ? ctx.L("geçerli", "valid") : string.Join("; ", load.Errors.Select(e => $"{Path.GetFileName(e.File)}: {e.Message}")));

        var daemonExe = SolovixLayout.Find(SolovixLayout.DaemonExeName, ctx.BinDirectory);
        Add("daemon_exe", daemonExe is null ? "fail" : "ok", daemonExe ?? ctx.L("bulunamadı", "not found"));

        using var client = ctx.CreateClient();
        if (await client.PingAsync(ct))
        {
            var st = await client.GetStatusAsync(ct);
            Add("daemon", "ok", $"pid {st.Daemon.Pid}, pipe {st.Daemon.Pipe}");
            Add("gateway", st.Gateway.Running ? "ok" : "fail", st.Gateway.Running ? st.Gateway.Url : st.Gateway.Error ?? "");
            foreach (var p in st.Pins.Where(p => p.Enabled))
            {
                Add($"pin_{p.Port}", p.Listening ? "ok" : "fail", p.Listening ? $"{p.Port} -> {p.Target}" : p.Error ?? "");
            }
            var online = st.Backends.Count(b => b.Online);
            Add("engines", online > 0 ? "ok" : "warn", $"{online}/{st.Backends.Count} online");
        }
        else
        {
            Add("daemon", "warn", ctx.L("çalışmıyor; başlatmak için: solovix start", "not running; start with: solovix start"));
        }

        Add("path", new PathRegistration(ctx.UserPath).IsRegistered(ctx.BinDirectory) ? "ok" : "warn", ctx.BinDirectory);
        var auto = new AutostartRegistration(ctx.RunKey);
        var beforeSignIn = new BootStartRegistration(ctx.Tasks).IsEnabled;
        Add("autostart", auto.IsEnabled || beforeSignIn ? "ok" : "warn", auto.Command ?? ctx.L("kapalı", "off"));
        Add("boot_start", "ok", beforeSignIn ? ctx.L("açık", "on") : ctx.L("kapalı", "off"));

        var ok = checks.All(c => c.State != "fail");
        ctx.Result(new JsonObject { ["ok"] = ok, ["checks"] = CliJson.Node(checks) }, () =>
        {
            foreach (var c in checks)
            {
                var mark = c.State switch { "ok" => ctx.Green("✓"), "warn" => ctx.Yellow("!"), _ => ctx.Red("✗") };
                ctx.Out.WriteLine($"{mark} {c.Name,-14} {c.Detail}");
            }
        });
        return ok ? ExitCodes.Ok : ExitCodes.Error;
    }
}
