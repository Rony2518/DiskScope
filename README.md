# DiskScope

DiskScope is a Windows disk-usage explorer. Scan a drive or folder, find the largest items, and drill into a scrollable treemap that shows every entry. Scans are read-only and can be paused or canceled.

## Download

Get the installer or portable ZIP from [GitHub Releases](https://github.com/Rony2518/DiskScope/releases/latest). Both target Windows x64 and include the .NET 10 desktop runtime. The installer adds a Start menu shortcut and a Windows **Installed apps** entry. For portable use, extract the ZIP and run `DiskScope.exe`. Close any running DiskScope window before updating.

## Build from source

Install the .NET 10 SDK on Windows, then run these commands from the repository:

```powershell
dotnet build -c Release
dotnet test -c Release
dotnet run --project src/DiskScope -c Release
```

To rebuild both release executables, run this from PowerShell 7 on Windows:

```powershell
./setup/Build-Installer.ps1 -OutputDirectory 'artifacts/release'
```

The build script publishes the portable app and installer under the chosen output directory and verifies the embedded payload hash. It uses Windows' included .NET Framework compiler for the setup and uninstall programs. The installer is unsigned. [Windows .NET Framework requirements](https://learn.microsoft.com/dotnet/framework/install/)

For a much smaller installer, run `./setup/Build-Installer.ps1 -FrameworkDependent`. This creates `artifacts/release-lite/DiskScope-Setup-Lite.exe` and a portable executable in `artifacts/release-lite/win-x64`. Both require the separately installed [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0). The standard installer includes the runtime for offline installation.

## Use

1. Select a drive and choose **Scan drive**, or choose **Scan folder** and select a directory. The drive picker displays total, used, and free space.
2. Follow scan counts, allocation, elapsed time, and the current directory in the status panel. Use **Pause** or **Cancel** while scanning. A canceled run leaves the last completed tree available.
3. Expand a folder with its arrow, or focus its row and use the keyboard arrow keys. Click a column heading to change the sort. For very wide folders, select **Load more** and press Enter, or double-click it.
4. Use **Show logical size** to switch the tree between allocated and logical file sizes. The drive percentage uses total volume capacity. Hover over a name to see its full path.
5. Open **Skipped** for unreadable paths and reparse points. Choose **Run as administrator** to restart DiskScope with elevation, then start a new scan to read locations your previous scan could not access.
6. In **Disk map**, select a folder tile to drill in, or select a file tile to reveal its row. Select a tree row to highlight its tile, and use the breadcrumbs to return to an ancestor. Hover for the full path, size, and percentage of the current folder.
7. Scroll the treemap to see every direct entry in the current folder, including zero-byte items. Entries are ordered by size in sections. Within each section, very small tiles get a minimum display area so they remain clickable. The tooltip gives the actual size and folder share. Use **Top items** for ranked bars or drag the divider to resize the chart.
8. In **Search**, combine a name substring, extension, minimum size, and modification date range. The end date is inclusive. Results are largest first and follow the selected size mode. Select **Show in tree**, double-click a result, or press Enter to locate it.
9. In **Insights**, pick the top 50 files or folders, file-type totals, older large files, known space hogs, application folders, or duplicates. Older large files are at least 100 MiB in the selected size mode and were last modified a year ago or earlier. Application attribution groups matching folder names across Program Files, ProgramData, and AppData. The row opens its largest location.
10. In **Duplicate files**, set a minimum logical size and choose **Find duplicates**. DiskScope reads candidates with matching lengths and groups equal SHA-256 hashes. The default minimum is 1 MiB. Files that are inaccessible or have changed since the scan are skipped. Hard-linked paths can appear in the same group, so duplicate rows do not measure reclaimable space.
11. Right-click a tree row for **Open in Explorer**, **Copy path**, or **Properties**. Choose **Refresh this folder** to scan that subtree and update its ancestors' totals. Other branches keep their previous results.
12. Choose **Move to Recycle Bin** for recoverable removal, or explicitly choose **Delete permanently**. Both display the path and last scanned size for confirmation. The Recycle Bin can keep using disk space until emptied. DiskScope blocks deletion of scan roots, protected locations, and folders containing system or reparse items. Windows can show an additional warning if an item cannot be recycled. [Windows Shell operation flags](https://learn.microsoft.com/windows/win32/api/shobjidl_core/nf-shobjidl_core-ifileoperation-setoperationflags)
13. Choose **Export report** to save all results and skipped entries as CSV, JSON, or HTML. Export reports contain full paths or reconstructable names, so share them accordingly.
14. The last completed scan is saved locally and reopened automatically on launch. Use **Reopen last scan** to reload it explicitly. The Dark or Light preference is also saved locally. DiskScope stores both under `%LOCALAPPDATA%\DiskScope`.

Folder totals sum the file entries that DiskScope could enumerate. Hard-linked paths are counted independently. Filesystem metadata and alternate data streams are outside the measured totals. Windows can return older directory metadata for files being actively written. These details, skipped paths, and live filesystem changes can make the tree total differ from the drive's used-space figure.

## Architecture

| Project | Responsibility |
| --- | --- |
| `src/DiskScope.Scanner` | Reads Win32 directory entries in 64 KiB batches on a bounded number of background workers. Captures the filesystem's allocation and logical sizes and aggregates totals after traversal. |
| `src/DiskScope` | WPF drive and folder picker, scan controls, tree, skipped-path list, treemap and bars, search, and insights. Search and insights read the completed scan on background workers. Duplicate hashing runs on demand. |
| `tests/DiskScope.Scanner.Tests` | Windows filesystem fixtures for access denial, junctions, empty and wide directories, long paths, locked files, pause and cancellation. |
| `setup` | Per-user installer and uninstaller source, Windows manifest, and reproducible packaging script. |

WPF was chosen for its Windows-native desktop integration, mature hierarchical controls, keyboard support, and straightforward self-contained .NET deployment. The scanner stores value-type records in an indexed list, with each node holding a name and integer links. Full file paths are constructed when requested. The scanner reads metadata through directory handles and skips reparse points, including junctions and symbolic links. [Win32 directory record reference](https://learn.microsoft.com/windows/win32/api/winbase/ns-winbase-file_id_both_dir_info)

The default wide-folder test creates 20,000 entries. To exercise the scanner with one million on a Windows volume with several GB of available space, run:

```powershell
$env:DISKSCOPE_MILLION_FILE_TEST = '1'
dotnet test -c Release --filter WideFolderKeepsEveryEntryAndRollsUpTotals
Remove-Item Env:DISKSCOPE_MILLION_FILE_TEST
```

## Contributing

Open an issue or pull request on GitHub. For bugs, include the DiskScope version, your Windows version, and steps to reproduce. Before attaching a report or screenshot, remove any file paths or names you want to keep private.

DiskScope source is available under the [MIT License](LICENSE). The bundled .NET runtime has its own license and notices.
