using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;

namespace FolderGitStatus
{
    /// <summary>
    /// The files and folders under the "Files on Disk" node: one folder tree, read on demand and
    /// kept in sync with the disk by a FileSystemWatcher (only the folders already expanded are read
    /// again; the others only update their expander arrow).
    /// </summary>
    internal sealed class DiskTree : IDisposable
    {
        private static readonly TimeSpan RefreshDelay = TimeSpan.FromMilliseconds(300);

        private readonly Dictionary<string, DiskFolderItem> _folders = new Dictionary<string, DiskFolderItem>(PathUtil.Comparer);
        private readonly HashSet<string> _dirty = new HashSet<string>(PathUtil.Comparer);
        private readonly object _dirtyGate = new object();
        private readonly FileSystemWatcher _watcher;
        private readonly JoinableTaskFactory _uiThread;
        private bool _refreshQueued;
        private bool _refreshAll;
        private bool _disposed;

        public DiskTree(string rootPath, bool isRepository)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            _uiThread = ThreadHelper.JoinableTaskFactory;
            RootPath = rootPath;
            Root = new DiskFolderItem(this, rootPath, FilesOnDiskState.NodeText,
                isRepository ? KnownMonikers.GitRepository : KnownMonikers.FolderClosed);
            _folders[rootPath] = Root;

            try
            {
                _watcher = new FileSystemWatcher(rootPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
                    InternalBufferSize = 64 * 1024,
                };
                _watcher.Created += (s, e) => OnChanged(e.FullPath);
                _watcher.Deleted += (s, e) => OnChanged(e.FullPath);
                _watcher.Renamed += (s, e) =>
                {
                    OnChanged(e.OldFullPath);
                    OnChanged(e.FullPath);
                };
                _watcher.Error += (s, e) =>
                {
                    Log.Debug($"Files on Disk: watcher error ({e.GetException()?.Message}); reading every expanded folder again");
                    QueueRefresh(all: true);
                };
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
            {
                Log.Write($"Files on Disk: cannot watch '{rootPath}': {ex.Message}");
            }
        }

        public string RootPath { get; }

        public DiskFolderItem Root { get; }

        public DiskFolderItem CreateFolder(string path)
        {
            var folder = new DiskFolderItem(this, path);
            _folders[path] = folder;
            return folder;
        }

        public void OnFolderLoaded(DiskFolderItem folder) => Log.Debug($"Files on Disk: reading '{folder.FullPath}'");

        /// <summary>
        /// An item removed from its folder, with everything under it.
        /// </summary>
        public void Release(DiskItem item)
        {
            if (item is DiskFolderItem folder)
            {
                foreach (var child in folder.Children.ToList())
                {
                    Release(child);
                }

                if (_folders.TryGetValue(folder.FullPath, out var registered) && ReferenceEquals(registered, folder))
                {
                    _folders.Remove(folder.FullPath);
                }
            }

            item.Dispose();
        }

        /// <summary>
        /// Entries shown for a folder: folders first, then files, by name. Hidden entries (".vs",
        /// ".git" on Windows) and the ".git" folder or file are left out.
        /// </summary>
        public static IReadOnlyList<(string Path, bool IsFolder)> ReadEntries(string folder)
        {
            try
            {
                return new DirectoryInfo(folder).EnumerateFileSystemInfos()
                    .Where(IsShown)
                    .Select(e => (Path: e.FullName, IsFolder: (e.Attributes & FileAttributes.Directory) != 0))
                    .OrderBy(e => e.IsFolder ? 0 : 1)
                    .ThenBy(e => System.IO.Path.GetFileName(e.Path), NaturalComparer.Instance)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                Log.Debug($"Files on Disk: cannot read '{folder}': {ex.Message}");
                return Array.Empty<(string, bool)>();
            }
        }

        public static bool HasEntries(string folder)
        {
            try
            {
                return new DirectoryInfo(folder).EnumerateFileSystemInfos().Any(IsShown);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return false;
            }
        }

        private static bool IsShown(FileSystemInfo entry) =>
            (entry.Attributes & FileAttributes.Hidden) == 0 &&
            !string.Equals(entry.Name, ".git", StringComparison.OrdinalIgnoreCase);

        private static bool IsInsideGitFolder(string path) =>
            path.IndexOf(@"\.git\", StringComparison.OrdinalIgnoreCase) >= 0 ||
            path.EndsWith(@"\.git", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A path was created, deleted or renamed: its folder is read again (and the path itself,
        /// if it is a folder, for its expander arrow).
        /// </summary>
        private void OnChanged(string path)
        {
            if (string.IsNullOrEmpty(path) || IsInsideGitFolder(path))
            {
                return;
            }

            lock (_dirtyGate)
            {
                _dirty.Add(path);
                var parent = Path.GetDirectoryName(path);
                if (parent != null)
                {
                    _dirty.Add(parent);
                }
            }

            QueueRefresh(all: false);
        }

        private void QueueRefresh(bool all)
        {
            lock (_dirtyGate)
            {
                _refreshAll |= all;
                if (_refreshQueued)
                {
                    return;
                }

                _refreshQueued = true;
            }

            _uiThread.RunAsync(RefreshLaterAsync).Task.FileAndForget("FolderGitStatus/FilesOnDiskRefresh");
        }

        /// <summary>
        /// Waits a moment, so a burst of changes (a checkout, a build) is applied at once.
        /// </summary>
        private async System.Threading.Tasks.Task RefreshLaterAsync()
        {
            await System.Threading.Tasks.Task.Delay(RefreshDelay);
            await _uiThread.SwitchToMainThreadAsync();
            ApplyRefresh();
        }

        private void ApplyRefresh()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            List<string> dirty;
            bool all;
            lock (_dirtyGate)
            {
                dirty = _dirty.ToList();
                all = _refreshAll;
                _dirty.Clear();
                _refreshAll = false;
                _refreshQueued = false;
            }

            if (_disposed)
            {
                return;
            }

            var folders = all
                ? _folders.Values.ToList()
                : dirty.Select(p => _folders.TryGetValue(p, out var f) ? f : null).Where(f => f != null).Distinct().ToList();

            // Parents first, so a folder removed by its parent is not read for nothing.
            foreach (var folder in folders.OrderBy(f => f.FullPath.Length))
            {
                folder.Refresh();
            }
        }

        public void Dispose()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_watcher != null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }

            Release(Root);
            _folders.Clear();
        }

        /// <summary>
        /// "file2" before "file10", like Solution Explorer and File Explorer.
        /// </summary>
        private sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new NaturalComparer();

            [System.Runtime.InteropServices.DllImport("shlwapi.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
            private static extern int StrCmpLogicalW(string x, string y);

            public int Compare(string x, string y) => StrCmpLogicalW(x, y);
        }
    }
}
