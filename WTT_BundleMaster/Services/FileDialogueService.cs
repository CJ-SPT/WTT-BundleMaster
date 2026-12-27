using Microsoft.Win32;
using System.Windows;

namespace WTT_BundleMaster;

public interface IFileDialogService
{
    Task<string?> PickDirectoryAsync(string title);
    Task<string?> PickSaveFileAsync(string filter, string title);
    Task<string?> PickFileAsync(string filter, string title);
}

public class WpfFileDialogService : IFileDialogService
{
    public Task<string?> PickDirectoryAsync(string title) => Application.Current.Dispatcher.InvokeAsync(() =>
    {
        var dialog = new OpenFolderDialog { Title = title };
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }).Task;

    public Task<string?> PickSaveFileAsync(string filter, string title) =>
        PickFile(new SaveFileDialog { Filter = filter, Title = title, DefaultExt = ".json" });

    public Task<string?> PickFileAsync(string filter, string title) =>
        PickFile(new OpenFileDialog { Filter = filter, Title = title });

    private static Task<string?> PickFile(FileDialog dialog) => Application.Current.Dispatcher.InvokeAsync(() =>
        dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FileName : null).Task;
}
