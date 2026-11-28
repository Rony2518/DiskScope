using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using DiskScope.Scanner;

namespace DiskScope;

public partial class MainWindow
{
    private bool deleting;

    private void InitializeElevation()
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        Elevate.IsEnabled = !elevated;
        if (elevated)
            Elevate.Content = "Running as administrator";
    }

    private void ElevateClick(object sender, RoutedEventArgs e)
    {
        if (scanCancellation != null || deleting || reportCancellation != null)
        {
            MessageBox.Show(this, "Finish or cancel the current operation first.", "DiskScope", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart-elevated")
                { UseShellExecute = true, Verb = "runas" });
            if (process != null)
                Close();
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode != 1223)
        {
            ShowActionError("Could not restart DiskScope as administrator.", exception);
        }
        catch (Win32Exception) { }
    }

    private void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? element = e.OriginalSource as Visual;
        while (element != null && element is not TreeViewItem)
            element = VisualTreeHelper.GetParent(element);
        if (element is TreeViewItem { DataContext: TreeRow { NodeId: not null } } item)
            item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
    }

    private bool TryTreeItem(out ScanResult scan, out int id, out string path)
    {
        if (result is { } current && Tree.SelectedItem is TreeRow { NodeId: int selected })
        {
            scan = current;
            id = selected;
            path = current.PathOf(id);
            return true;
        }
        scan = null!;
        id = -1;
        path = "";
        return false;
    }

    private void TreeMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (!TryTreeItem(out var scan, out int id, out string path))
        {
            e.Handled = true;
            return;
        }
        bool idle = scanCancellation == null && !deleting && cacheLoad == null;
        RefreshFolderMenu.IsEnabled = idle && scan[id].IsFolder;
        PermanentMenu.IsEnabled = RecycleMenu.IsEnabled = idle && id != 0 && !FileActions.IsProtected(path);
    }

    private void OpenExplorerClick(object sender, RoutedEventArgs e) => RunPathAction("Could not open Explorer.", (path, folder) =>
    {
        var start = folder ? new ProcessStartInfo(path) { Verb = "open" }
            : new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"");
        start.UseShellExecute = true;
        using var process = Process.Start(start);
    });

    private void CopyPathClick(object sender, RoutedEventArgs e) =>
        RunPathAction("Could not copy the path.", (path, _) => Clipboard.SetText(path));

    private void PropertiesClick(object sender, RoutedEventArgs e) => RunPathAction("Could not open properties.",
        (path, _) => FileActions.ShowProperties(path, new WindowInteropHelper(this).Handle));

    private void RunPathAction(string error, Action<string, bool> action)
    {
        if (!TryTreeItem(out var scan, out int id, out string path))
            return;
        try { action(path, scan[id].IsFolder); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or ExternalException or ArgumentException)
        {
            ShowActionError(error, exception);
        }
    }

    private async void RefreshFolderClick(object sender, RoutedEventArgs e)
    {
        if (TryTreeItem(out var scan, out int id, out string path) && scan[id].IsFolder)
            await Scan(path, id);
    }

    private async void RecycleClick(object sender, RoutedEventArgs e) => await DeleteSelected(recycle: true);
    private async void PermanentClick(object sender, RoutedEventArgs e) => await DeleteSelected(recycle: false);

    private async Task DeleteSelected(bool recycle)
    {
        if (deleting || scanCancellation != null || cacheLoad != null || !TryTreeItem(out var scan, out int id, out string path) || id == 0)
            return;

        deleting = true;
        SetScanning(false);
        var node = scan[id];
        string parentPath = scan.PathOf(node.ParentId);
        bool attempted = false, succeeded = false;
        try
        {
            Status.Text = "Checking item before deletion…";
            CurrentPath.Text = path;
            await Task.Run(() =>
            {
                FileActions.ValidateDelete(path, node.IsFolder, recycle, walkFolder: true);
                CheckScannedFile(path, node);
            });
            if (!IsLoaded)
                return;

            string title = recycle ? "Move to Recycle Bin" : "Permanently delete";
            string estimate = Display.Bytes(node.AllocatedBytes);
            string consequence = recycle ? "Space becomes available after the Recycle Bin is emptied."
                : "This action cannot be undone.";
            var choice = MessageBox.Show(this, $"{title}?\n\n{path}\n\nLast scanned size on disk: {estimate}\n{consequence}",
                "DiskScope", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (choice != MessageBoxResult.Yes)
            {
                Status.Text = "Deletion canceled.";
                return;
            }

            attempted = true;
            if (recycle)
            {
                CheckScannedFile(path, node);
                FileActions.Delete(path, node.IsFolder, recycle, new WindowInteropHelper(this).Handle);
            }
            else
            {
                await Task.Run(() =>
                {
                    CheckScannedFile(path, node);
                    FileActions.Delete(path, node.IsFolder, recycle, 0);
                });
            }

            var updated = await Task.Run(() => scan.ReplaceSubtree(id, null));
            ApplyResult(updated, parentPath);
            QueueCache(updated);
            succeeded = true;
            Status.Text = recycle ? "Removed from its original location." : "Permanently deleted.";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "Deletion canceled.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception or ExternalException or ArgumentException)
        {
            Status.Text = "Could not complete the deletion.";
            ShowActionError("Could not complete the deletion.", exception);
        }
        finally
        {
            deleting = false;
            SetScanning(false);
        }
        if (attempted && !succeeded && IsLoaded)
            await Scan(parentPath, node.ParentId);
    }

    private static void CheckScannedFile(string path, ScanNode node)
    {
        if (node.IsFolder)
            return;
        var live = new FileInfo(path);
        if (live.Length != node.LogicalBytes || live.LastWriteTimeUtc.ToFileTimeUtc() != node.ModifiedFileTime)
            throw new IOException("The file changed after the scan. Refresh its folder and try again.");
    }

    private void ShowActionError(string title, Exception exception) =>
        MessageBox.Show(this, $"{title}\n\n{exception.Message}", "DiskScope", MessageBoxButton.OK, MessageBoxImage.Warning);
}
