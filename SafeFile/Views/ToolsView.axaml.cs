using System.IO;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using SafeFile.ViewModels;

namespace SafeFile.Views;

public partial class ToolsView : UserControl
{
    public ToolsView() => InitializeComponent();

    private void OnHashFileDragOver(object? sender, DragEventArgs e)
    {
        var accepts = DroppedFile(e) is not null;
        e.DragEffects = accepts ? DragDropEffects.Copy : DragDropEffects.None;
        (sender as Border)?.Classes.Set("drag-active", accepts);
        e.Handled = true;
    }

    private void OnHashFileDragLeave(object? sender, DragEventArgs e) =>
        (sender as Border)?.Classes.Set("drag-active", false);

    private void OnHashFileDrop(object? sender, DragEventArgs e)
    {
        (sender as Border)?.Classes.Set("drag-active", false);
        if (DroppedFile(e) is { } path && DataContext is ToolsViewModel viewModel)
            viewModel.SelectHashFile(path);
        e.Handled = true;
    }

    /// <summary>The path of the dropped file, when exactly one file is dropped.</summary>
    private static string? DroppedFile(DragEventArgs e)
    {
        var paths = e.DataTransfer.TryGetFiles()?.Select(item => item.TryGetLocalPath()).ToArray() ?? [];
        return paths.Length == 1 && File.Exists(paths[0]) ? paths[0] : null;
    }
}
