using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ProductionPlus;

/// <summary>Pop-out player for the "How it works" videos. One at a time: opening another replaces it. Space pauses, Esc closes.</summary>
public sealed class VideoWindow : Window
{
    private static VideoWindow? _open;
    private static double _volume = 0.8;      // kept while the launcher is open
    private readonly MediaElement _video = new() { LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Close, Stretch = Stretch.Uniform };
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 18, 0), FontFamily = new FontFamily("Consolas") };
    private readonly Button _play = new() { Content = "Pause", Width = 86 };
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _playing, _moving;

    public static void Play(Window owner, string file, string title)
    {
        if (!System.IO.File.Exists(file)) throw new System.IO.FileNotFoundException($"The {title} video isn't in this install.");
        _open?.Close();
        _open = new VideoWindow(owner, file, title);
        _open.Show();
    }

    private VideoWindow(Window owner, string file, string title)
    {
        Title = title + ": how it works"; Owner = owner; Icon = owner.Icon; Style = (Style)FindResource("DarkWindow");
        Width = 1120; Height = 730; MinWidth = 560; MinHeight = 400; WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        bool test = Environment.GetCommandLineArgs().Contains("--noactivate");      // checks: no focus, no sound
        ShowActivated = !test; _video.IsMuted = test;

        var volume = new Slider { Minimum = 0, Maximum = 1, Value = _volume, Width = 110, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true };
        volume.ValueChanged += (_, e) => _video.Volume = _volume = e.NewValue;
        _video.Volume = _volume;
        System.Windows.Automation.AutomationProperties.SetName(volume, "Volume"); System.Windows.Automation.AutomationProperties.SetName(_seek, "Position");
        var right = new StackPanel { Orientation = Orientation.Horizontal, Children = { _time, new TextBlock { Text = "Volume", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) }, volume } };
        var bar = new DockPanel { Margin = new Thickness(14, 10, 18, 12) };
        _play.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(_play, Dock.Left); DockPanel.SetDock(right, Dock.Right);
        bar.Children.Add(_play); bar.Children.Add(right); bar.Children.Add(_seek);
        var all = new DockPanel(); DockPanel.SetDock(bar, Dock.Bottom);
        all.Children.Add(bar); all.Children.Add(new Border { Background = Brushes.Black, Child = _video });
        Content = all;

        _play.Click += (_, _) => Toggle();
        _video.MouseLeftButtonDown += (_, _) => Toggle();
        _seek.ValueChanged += (_, e) => { if (!_moving && _video.NaturalDuration.HasTimeSpan) _video.Position = _video.NaturalDuration.TimeSpan * e.NewValue; };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); else if (e.Key == Key.Space) { Toggle(); e.Handled = true; } };
        _video.MediaEnded += (_, _) => Set(false);
        _video.MediaFailed += (_, _) =>      // Windows without its media parts (the N editions): use the PC's own player
        {
            Close();
            try { Process.Start(new ProcessStartInfo(file) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show(owner, "This PC can't play the video:\n" + ex.Message, "Production+", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };
        _tick.Tick += (_, _) =>
        {
            if (!_video.NaturalDuration.HasTimeSpan) return;
            var all2 = _video.NaturalDuration.TimeSpan;
            _moving = true; _seek.Value = _video.Position / all2; _moving = false;
            _time.Text = _video.Position.ToString(@"m\:ss") + " / " + all2.ToString(@"m\:ss");
        };
        Loaded += (_, _) => { _video.Source = new Uri(file); Set(true); _tick.Start(); };
        Closed += (_, _) => { _tick.Stop(); _video.Close(); if (_open == this) _open = null; };
    }

    private void Set(bool play) { _playing = play; if (play) _video.Play(); else _video.Pause(); _play.Content = play ? "Pause" : "Play"; }

    private void Toggle()
    {
        if (!_playing && _video.NaturalDuration.HasTimeSpan && _video.Position >= _video.NaturalDuration.TimeSpan - TimeSpan.FromMilliseconds(100)) _video.Position = TimeSpan.Zero;      // at the end: from the top
        Set(!_playing);
    }
}
