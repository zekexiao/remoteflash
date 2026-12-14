using Avalonia;
using Avalonia.Controls;

namespace RemoteFlash.App.Views;

public partial class IncomingConnectionsDetailsWindow : Window
{
    public IncomingConnectionsDetailsWindow()
    {
        InitializeComponent();
        Title = Strings.IncomingConnectionsTitle;
    }

    internal Avalonia.Controls.Controls Cards => Rows.Children;

    internal double MeasureHeight(double width, double availableHeight)
    {
        Width = width;
        DetailsScroll.MaxHeight = Math.Clamp(availableHeight - 2, 0, 370);
        Frame.Measure(new Size(width, double.PositiveInfinity));
        return Frame.DesiredSize.Height;
    }
}
