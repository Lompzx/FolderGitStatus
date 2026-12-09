using System;
using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.IO;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Utilities;

namespace FolderGitStatus
{
    /// <summary>
    /// Whether the "Files on Disk" node is shown. Set by the package from the options; the node's
    /// collection may be created by Solution Explorer before the package loads, and follows it.
    /// </summary>
    internal static class FilesOnDiskState
    {
        public const string NodeText = "Files on Disk";

        public static bool Enabled { get; private set; }

        /// <summary>
        /// Raised on the UI thread when <see cref="Enabled"/> changes.
        /// </summary>
        public static event EventHandler Changed;

        /// <summary>
        /// Raised on the UI thread when the solution closes, so the node stops watching the disk
        /// even if Solution Explorer does not report the solution node as disposed.
        /// </summary>
        public static event EventHandler SolutionClosed;

        public static void OnSolutionClosed()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            SolutionClosed?.Invoke(null, EventArgs.Empty);
        }

        public static void Set(bool enabled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Enabled != enabled)
            {
                Enabled = enabled;
                Log.Write($"Files on Disk {(enabled ? "on" : "off")}");
                Changed?.Invoke(null, EventArgs.Empty);
            }
        }
    }

    /// <summary>
    /// Adds the "Files on Disk" node under the solution node: the folder tree of the repository
    /// that contains the solution (or of the solution's folder, outside a repository), including
    /// the files that are in no project.
    /// </summary>
    [Export(typeof(IAttachedCollectionSourceProvider))]
    [Name("FolderGitStatus.FilesOnDisk")]
    [Order(After = HierarchyItemsProviderNames.Contains)]
    internal sealed class FilesOnDiskProvider : AttachedCollectionSourceProvider<IVsHierarchyItem>
    {
        protected override IAttachedCollectionSource CreateCollectionSource(IVsHierarchyItem item, string relationshipName)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (relationshipName != KnownRelationships.Contains || item?.Parent != null)
            {
                return null;
            }

            var identity = item.HierarchyIdentity;
            if (!identity.IsRoot || !(identity.NestedHierarchy is IVsSolution solution) || IsOpenFolder(solution))
            {
                return null;
            }

            return new SolutionNodeSource(item, solution);
        }

        /// <summary>
        /// In Open Folder mode Solution Explorer already shows the folder.
        /// </summary>
        private static bool IsOpenFolder(IVsSolution solution)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return ErrorHandler.Succeeded(solution.GetProperty((int)__VSPROPID7.VSPROPID_IsInOpenFolderMode, out var value)) &&
                value is bool openFolder && openFolder;
        }

        /// <summary>
        /// The children this extension adds to the solution node: the "Files on Disk" node, or nothing.
        /// </summary>
        private sealed class SolutionNodeSource : IAttachedCollectionSource, INotifyPropertyChanged
        {
            private readonly IVsHierarchyItem _solutionItem;
            private readonly IVsSolution _solution;
            private readonly ObservableCollection<DiskItem> _items = new ObservableCollection<DiskItem>();
            private DiskTree _tree;
            private bool _disposed;

            public SolutionNodeSource(IVsHierarchyItem solutionItem, IVsSolution solution)
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                _solutionItem = solutionItem;
                _solution = solution;
                FilesOnDiskState.Changed += OnStateChanged;
                FilesOnDiskState.SolutionClosed += OnSolutionClosed;
                _solutionItem.PropertyChanged += OnSolutionItemPropertyChanged;
                Update();
            }

            public event PropertyChangedEventHandler PropertyChanged;

            public object SourceItem => _solutionItem;

            public bool HasItems => _items.Count > 0;

            public IEnumerable Items => _items;

            private void OnStateChanged(object sender, EventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Update();
            }

            private void OnSolutionClosed(object sender, EventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                Dispose();
            }

            private void OnSolutionItemPropertyChanged(object sender, PropertyChangedEventArgs e)
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (e.PropertyName == nameof(ISupportDisposalNotification.IsDisposed) && _solutionItem.IsDisposed)
                {
                    Dispose();
                }
            }

            private void Update()
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                if (_disposed)
                {
                    return;
                }

                if (FilesOnDiskState.Enabled && _tree == null)
                {
                    var root = FindRoot(out var isRepository);
                    if (root == null)
                    {
                        return;
                    }

                    _tree = new DiskTree(root, isRepository);
                    _items.Add(_tree.Root);
                    Log.Write($"Files on Disk: showing '{root}'");
                }
                else if (!FilesOnDiskState.Enabled && _tree != null)
                {
                    RemoveTree();
                }
                else
                {
                    return;
                }

                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasItems)));
            }

            private void RemoveTree()
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                _items.Clear();
                _tree?.Dispose();
                _tree = null;
            }

            /// <summary>
            /// The root of the repository that contains the solution, or else the solution's folder.
            /// </summary>
            private string FindRoot(out bool isRepository)
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                isRepository = false;
                if (ErrorHandler.Failed(_solution.GetSolutionInfo(out var directory, out _, out _)))
                {
                    return null;
                }

                var solutionDirectory = PathUtil.Normalize(directory);
                if (solutionDirectory == null || !Directory.Exists(solutionDirectory))
                {
                    return null;
                }

                for (var dir = solutionDirectory; dir != null; dir = Path.GetDirectoryName(dir))
                {
                    var dotGit = Path.Combine(dir, ".git");
                    if (Directory.Exists(dotGit) || File.Exists(dotGit))
                    {
                        isRepository = true;
                        return PathUtil.GetActualCase(dir);
                    }
                }

                return PathUtil.GetActualCase(solutionDirectory);
            }

            private void Dispose()
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                if (!_disposed)
                {
                    _disposed = true;
                    FilesOnDiskState.Changed -= OnStateChanged;
                    FilesOnDiskState.SolutionClosed -= OnSolutionClosed;
                    _solutionItem.PropertyChanged -= OnSolutionItemPropertyChanged;
                    RemoveTree();
                }
            }
        }
    }

    /// <summary>
    /// The children of a folder under "Files on Disk": the folder item is its own collection.
    /// </summary>
    [Export(typeof(IAttachedCollectionSourceProvider))]
    [Name("FolderGitStatus.FilesOnDiskFolder")]
    [Order(Before = HierarchyItemsProviderNames.Contains)]
    internal sealed class DiskFolderProvider : AttachedCollectionSourceProvider<DiskFolderItem>
    {
        protected override IAttachedCollectionSource CreateCollectionSource(DiskFolderItem item, string relationshipName) =>
            relationshipName == KnownRelationships.Contains ? item : null;
    }
}
