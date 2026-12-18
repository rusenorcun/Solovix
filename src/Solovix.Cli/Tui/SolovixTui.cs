using System.Collections.ObjectModel;
using Terminal.Gui.App;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace Solovix.Cli.Tui;

/// <summary>The Terminal.Gui v2 window over <see cref="TuiController"/>: header, engines, activity, log tail, command line.</summary>
public static class SolovixTui
{
    public static async Task<int> RunAsync(CliContext ctx, CancellationToken ct)
    {
        using var controller = new TuiController(ctx);
        await controller.RefreshAsync(ct);

        using var app = Application.Create();
        app.Init();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var window = new MainWindow(app, controller, cts.Token);
        try
        {
            app.Run(window);
        }
        finally
        {
            cts.Cancel();
            window.Dispose();
        }
        return 0;
    }

    private sealed class MainWindow : Window
    {
        private readonly IApplication _app;
        private readonly TuiController _c;
        private readonly CancellationToken _ct;
        private readonly Label _header = new() { X = 0, Y = 0, Width = Dim.Fill(), Height = 1 };
        private readonly Label _vramText = new() { X = 0, Y = 1, Width = 30 };
        private readonly ProgressBar _vram = new() { X = 30, Y = 1, Width = Dim.Percent(35), Height = 1 };
        private readonly Label _ramText;
        private readonly ProgressBar _ram;
        private readonly ListView _engines = new() { Width = Dim.Fill(), Height = Dim.Fill() };
        private readonly ListView _activity = new() { Width = Dim.Fill(), Height = Dim.Fill() };
        private readonly ListView _log = new() { Width = Dim.Fill(), Height = Dim.Fill() };
        private readonly TextField _input = new() { X = 2, Y = Pos.AnchorEnd(1), Width = Dim.Fill() };
        private readonly ObservableCollection<string> _engineItems = [];
        private readonly ObservableCollection<string> _activityItems = [];
        private readonly ObservableCollection<string> _logItems = [];
        private bool _offeredStart;
        private bool _busy;

        public MainWindow(IApplication app, TuiController c, CancellationToken ct)
        {
            _app = app;
            _c = c;
            _ct = ct;
            Title = "Solovix — " + c.L("? yardım · q çıkış", "? help · q quit");
            _ramText = new Label { X = Pos.Right(_vram) + 2, Y = 1, Width = 30 };
            // Labels treat the first '_' as a hotkey marker and hide it ("smallest_model_first" would lose one).
            foreach (var label in new[] { _header, _vramText, _ramText }) label.HotKeySpecifier = new System.Text.Rune(0xFFFF);
            _ram = new ProgressBar { X = Pos.Right(_ramText), Y = 1, Width = Dim.Fill(), Height = 1 };

            var left = new FrameView { Title = c.L("Motorlar", "Engines"), X = 0, Y = 2, Width = Dim.Percent(55), Height = Dim.Percent(60) };
            var right = new FrameView { Title = c.L("Bellek · istek · kuyruk", "Memory · request · queue"), X = Pos.Right(left), Y = 2, Width = Dim.Fill(), Height = Dim.Percent(60) };
            var bottom = new FrameView { Title = c.L("Günlük", "Log"), X = 0, Y = Pos.Bottom(left), Width = Dim.Fill(), Height = Dim.Fill(1) };
            var prompt = new Label { Text = "> ", X = 0, Y = Pos.AnchorEnd(1), Width = 2 };

            _engines.SetSource(_engineItems);
            _activity.SetSource(_activityItems);
            _log.SetSource(_logItems);
            left.Add(_engines);
            right.Add(_activity);
            bottom.Add(_log);
            Add(_header, _vramText, _vram, _ramText, _ram, left, right, bottom, prompt, _input);

            _engines.KeyDown += OnListKey;
            _activity.KeyDown += OnListKey;
            _log.KeyDown += OnListKey;
            _input.KeyDown += OnInputKey;

            c.Changed += () => _app.Invoke(Render);
            Render();
            _app.AddTimeout(TimeSpan.FromSeconds(1), () =>
            {
                if (_ct.IsCancellationRequested) return false;
                _ = Task.Run(() => _c.RefreshAsync(_ct));
                return true;
            });
        }

        private void Render()
        {
            var s = _c.State;
            _header.Text = s.Header;
            _vramText.Text = s.VramText;
            _vram.Fraction = (float)s.VramFraction;
            _ramText.Text = s.RamText;
            _ram.Fraction = (float)s.RamFraction;
            Sync(_engineItems, s.Engines.Select(e => e.Text));
            Sync(_activityItems, s.Activity.Select(e => e.Text));
            var log = _c.Log;
            var atEnd = _logItems.Count == 0 || _log.SelectedItem is null || _log.SelectedItem >= _logItems.Count - 1;
            Sync(_logItems, log);
            if (atEnd && _logItems.Count > 0) _log.SelectedItem = _logItems.Count - 1;

            if (_c.QuitRequested)
            {
                _app.RequestStop();
                return;
            }
            if (_c.NeedsDaemon && !_offeredStart)
            {
                _offeredStart = true;
                var answer = MessageBox.Query(_app, "Solovix",
                    _c.L("Solovix arka plan servisi çalışmıyor. Şimdi başlatılsın mı?", "The Solovix daemon is not running. Start it now?"),
                    _c.L("Hayır", "No"), _c.L("Başlat", "Start")); // the last button is the default one
                if (answer == 1) Run(_c.StartDaemonAsync);
            }
            if (!_c.NeedsDaemon) _offeredStart = false;
        }

        private static void Sync(ObservableCollection<string> target, IEnumerable<string> items)
        {
            var list = items.ToList();
            if (target.SequenceEqual(list)) return;
            for (var i = 0; i < list.Count; i++)
            {
                if (i < target.Count)
                {
                    if (target[i] != list[i]) target[i] = list[i];
                }
                else
                {
                    target.Add(list[i]);
                }
            }
            while (target.Count > list.Count) target.RemoveAt(target.Count - 1);
        }

        private void Run(Func<CancellationToken, Task> action)
        {
            if (_busy) return;
            _busy = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    await action(_ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _c.Append("! " + ex.Message);
                }
                finally
                {
                    _busy = false;
                }
            });
        }

        private string? SelectedModel()
        {
            if (_engines.HasFocus && _engines.SelectedItem is int i && i < _c.State.Engines.Count) return _c.State.Engines[i].ModelId;
            if (_activity.HasFocus && _activity.SelectedItem is int j && j < _c.State.Activity.Count) return _c.State.Activity[j].ModelId;
            return null;
        }

        private string? SelectedProvider()
        {
            if (_engines.HasFocus && _engines.SelectedItem is int i && i < _c.State.Engines.Count) return _c.State.Engines[i].ProviderKey;
            return null;
        }

        private void ToggleTakeoverOnSelected()
        {
            var provider = SelectedProvider();
            if (provider is null)
            {
                _c.Append(_c.L("Önce Motorlar listesinden bir sağlayıcı seçin.", "Select a provider in the Engines list first."));
                return;
            }

            var groupItems = _c.State.TakeoverEngines
                .Where(t => string.Equals(t.Group, provider, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var release = groupItems.Count > 0 && groupItems.All(t => t.State == Solovix.Core.Takeover.TakeoverStatusKind.ThroughSolovix && t.ManagedBySolovix);

            Run(async ct =>
            {
                var tr = _c.L("tr", "en") == "tr";
                var preview = await _c.PreviewTakeoverAsync(provider, release, ct);
                if (preview.Skipped.FirstOrDefault(s => s.ErrorCode == "port_in_use") is { } conflict)
                {
                    int? retry = null;
                    _app.Invoke(() => retry = MessageBox.Query(_app, "Solovix",
                        conflict.Message(tr),
                        _c.L("Kapat", "Close"), _c.L("Tekrar dene", "Try again")));
                    if (retry == 1) _app.Invoke(ToggleTakeoverOnSelected);
                    return;
                }
                if (preview.Skipped.Count > 0 && preview.Previews.Count == 0)
                {
                    var skip = preview.Skipped[0];
                    var guide = skip.Guide(tr);
                    var body = guide.Count > 0
                        ? skip.Message(tr) + "\n\n" + string.Join("\n", guide.Select((g, idx) => $"{idx + 1}. {g}"))
                        : skip.Message(tr);
                    _app.Invoke(() => MessageBox.Query(_app, "Solovix", body, _c.L("Tamam", "OK")));
                    return;
                }

                var pending = preview.Previews.Where(p => !p.AlreadySatisfied).ToList();
                if (pending.Count == 0)
                {
                    var msg = preview.Previews.FirstOrDefault()?.Changes(tr).FirstOrDefault() ?? _c.L("Değişecek bir şey yok.", "Nothing to change.");
                    _c.Append(msg);
                    return;
                }

                var lines = pending.SelectMany(p => new[] { p.Name + ":" }.Concat(p.Changes(tr).Select(c => "  " + c)));
                int? confirm = null;
                _app.Invoke(() => confirm = MessageBox.Query(_app, "Solovix",
                    string.Join("\n", lines) + "\n\n" + _c.L("Uygulansın mı?", "Apply?"),
                    _c.L("İptal", "Cancel"), _c.L("Uygula", "Apply")));
                if (confirm != 1) return;

                var applied = await _c.ApplyTakeoverAsync(provider, release, ct);
                if (applied.Results.FirstOrDefault(r => r.ErrorCode == "port_in_use") is { } runtimeConflict)
                {
                    int? retry = null;
                    _app.Invoke(() => retry = MessageBox.Query(_app, "Solovix",
                        runtimeConflict.Message(tr),
                        _c.L("Kapat", "Close"), _c.L("Tekrar dene", "Try again")));
                    if (retry == 1) _app.Invoke(ToggleTakeoverOnSelected);
                }
                else if (applied.Results.FirstOrDefault(r => !r.Ok && r.Guide(tr).Count > 0) is { } manual)
                {
                    var steps = manual.Message(tr) + "\n\n" + string.Join("\n", manual.Guide(tr).Select((g, idx) => $"{idx + 1}. {g}"));
                    _app.Invoke(() => MessageBox.Query(_app, "Solovix", steps, _c.L("Tamam", "OK")));
                }
            });
        }

        private void OnListKey(object? sender, Key key)
        {
            if (key == Key.U || key == Key.L || key == Key.P)
            {
                if (SelectedModel() is { } id)
                    Run(t => key == Key.U ? _c.UnloadAsync(id, t) : key == Key.L ? _c.LoadAsync(id, t) : _c.ParkAsync(id, t));
                else _c.Append(_c.L("Önce listeden bir model seçin.", "Select a model in a list first."));
            }
            else if (key == Key.T) ToggleTakeoverOnSelected();
            else if (key == Key.G) Run(_c.ToggleGamingAsync);
            else if (key == Key.R) Run(_c.ScanAsync);
            else if (key == Key.Q) _app.RequestStop();
            else if (key == (Key)'?') _c.Append(_c.HelpLines());
            else if (key == (Key)'/' || key == (Key)':')
            {
                _input.Text = "/";
                _input.SetFocus();
                _input.InsertionPoint = 1;
            }
            else return;
            key.Handled = true;
        }

        private void OnInputKey(object? sender, Key key)
        {
            if (key == Key.Enter)
            {
                var line = _input.Text ?? "";
                _input.Text = "";
                Run(t => _c.SubmitAsync(line, t));
                key.Handled = true;
            }
            else if (key == Key.Tab)
            {
                var line = _input.Text ?? "";
                var completed = TuiCompletion.Complete(_c.Root, line, _c.State, out var candidates);
                if (completed == line && candidates.Count > 1) _c.Append("  " + string.Join("  ", candidates.Take(40)));
                _input.Text = completed;
                _input.InsertionPoint = completed.Length;
                key.Handled = true;
            }
            else if (key == Key.Esc)
            {
                _input.Text = "";
                _engines.SetFocus();
                key.Handled = true;
            }
        }
    }
}
