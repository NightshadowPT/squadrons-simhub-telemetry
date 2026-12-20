using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SquadronsTelemetry.Core.Models;

namespace SquadronsTelemetry.App;

public partial class RegionPickerWindow : Window
{
    private bool _dragging;
    private Point _startPt;

    public NormalizedScreenRect? SelectedRegion { get; private set; }

    public RegionPickerWindow()
    {
        InitializeComponent();
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;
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

        double screenW = Math.Max(1.0, ActualWidth > 10 ? ActualWidth : SystemParameters.PrimaryScreenWidth);
        double screenH = Math.Max(1.0, ActualHeight > 10 ? ActualHeight : SystemParameters.PrimaryScreenHeight);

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
