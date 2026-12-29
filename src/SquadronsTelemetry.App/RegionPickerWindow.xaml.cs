using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App;

public partial class RegionPickerWindow : Window
{
    private readonly DispatcherTimer _countdownTimer;
    private int _countdownRemaining = 3;
    private bool _selectionReady;
    private bool _dragging;
    private Point _startPt;

    public NormalizedScreenRect? SelectedRegion { get; private set; }

    public RegionPickerWindow(int countdownSeconds = 3)
    {
        InitializeComponent();

        // Span full multi-monitor virtual desktop (supports secondary monitors & VR mirrors)
        double vx = SystemParameters.VirtualScreenLeft;
        double vy = SystemParameters.VirtualScreenTop;
        double vw = SystemParameters.VirtualScreenWidth;
        double vh = SystemParameters.VirtualScreenHeight;
        if (vw < 100 || vh < 100)
        {
            vx = 0;
            vy = 0;
            vw = SystemParameters.PrimaryScreenWidth;
            vh = SystemParameters.PrimaryScreenHeight;
        }

        Left = vx;
        Top = vy;
        Width = vw;
        Height = vh;

        _countdownRemaining = Math.Clamp(countdownSeconds, 0, 10);
        _countdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _countdownTimer.Tick += OnCountdownTick;

        if (_countdownRemaining <= 0)
        {
            EnterSelectionMode();
        }
        else
        {
            Cursor = Cursors.Arrow;
            CountdownHeadline.Text = $"SWITCH TO YOUR GAME WINDOW — STARTING IN {_countdownRemaining}s";
            _countdownTimer.Start();
        }

        Closed += (_, _) => _countdownTimer.Stop();
    }

    private void OnCountdownTick(object? sender, EventArgs e)
    {
        _countdownRemaining--;
        if (_countdownRemaining <= 0)
        {
            EnterSelectionMode();
        }
        else
        {
            CountdownHeadline.Text = $"SWITCH TO YOUR GAME WINDOW — STARTING IN {_countdownRemaining}s";
        }
    }

    private void EnterSelectionMode()
    {
        _countdownTimer.Stop();
        _selectionReady = true;
        CountdownBanner.Visibility = Visibility.Collapsed;
        DragInstructionBanner.Visibility = Visibility.Visible;
        Cursor = Cursors.Cross;
        Activate();
        Focus();
    }

    private void OnPickNowClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        EnterSelectionMode();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        SelectedRegion = null;
        DialogResult = false;
        Close();
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedRegion = null;
            DialogResult = false;
            Close();
        }
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_selectionReady)
            return;

        _dragging = true;
        _startPt = e.GetPosition(RootGrid);
        RootGrid.CaptureMouse();

        Canvas.SetLeft(SelectionRect, _startPt.X);
        Canvas.SetTop(SelectionRect, _startPt.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        SelectionRect.Visibility = Visibility.Visible;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
            return;

        Point cur = e.GetPosition(RootGrid);
        double x = Math.Min(_startPt.X, cur.X);
        double y = Math.Min(_startPt.Y, cur.Y);
        double w = Math.Abs(cur.X - _startPt.X);
        double h = Math.Abs(cur.Y - _startPt.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
            return;

        _dragging = false;
        RootGrid.ReleaseMouseCapture();

        Point cur = e.GetPosition(RootGrid);
        double x = Math.Min(_startPt.X, cur.X);
        double y = Math.Min(_startPt.Y, cur.Y);
        double w = Math.Abs(cur.X - _startPt.X);
        double h = Math.Abs(cur.Y - _startPt.Y);

        double screenW = Math.Max(1.0, ActualWidth > 10 ? ActualWidth : SystemParameters.VirtualScreenWidth);
        double screenH = Math.Max(1.0, ActualHeight > 10 ? ActualHeight : SystemParameters.VirtualScreenHeight);

        if (w >= 8 && h >= 4)
        {
            SelectedRegion = new NormalizedScreenRect(
                Left: (float)Math.Clamp(x / screenW, 0.0, 0.995),
                Top: (float)Math.Clamp(y / screenH, 0.0, 0.995),
                Width: (float)Math.Clamp(w / screenW, 0.006, 1.0 - x / screenW),
                Height: (float)Math.Clamp(h / screenH, 0.005, 1.0 - y / screenH));
            DialogResult = true;
        }
        else
        {
            SelectedRegion = null;
            DialogResult = false;
        }

        Close();
    }
}
