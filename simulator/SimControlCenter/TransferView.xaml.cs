using System.Windows;
using System.Windows.Controls;

namespace SimControlCenter;

public partial class TransferView : UserControl
{
    public TransferView() => InitializeComponent();

    private void OnFileDrag(object sender, DragEventArgs e)
    {
        bool accept = DataContext is MainViewModel { CanSubmit: true } &&
                      e.Data.GetDataPresent(DataFormats.FileDrop) && e.AllowedEffects.HasFlag(DragDropEffects.Copy);
        e.Effects = accept ? DragDropEffects.Copy : DragDropEffects.None;
        ((Border)sender).Tag = accept ? "drag" : null;
        e.Handled = true;
    }

    private void OnFileLeave(object sender, DragEventArgs e) => ((Border)sender).Tag = null;

    private void OnFileDrop(object sender, DragEventArgs e)
    {
        var zone = (Border)sender;
        zone.Tag = null;
        e.Effects = e.AllowedEffects.HasFlag(DragDropEffects.Copy) && AddDrop(zone, e.Data) > 0
            ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    internal int AddDrop(Border zone, IDataObject data)
    {
        if (DataContext is not MainViewModel { CanSubmit: true } vm ||
            data.GetData(DataFormats.FileDrop) is not string[] files) return 0;
        return vm.QueueFiles(zone == DownZone, files);
    }
}
