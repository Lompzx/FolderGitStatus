using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace FolderGitStatus
{
    /// <summary>
    /// A file or folder of the "Files on Disk" node. These are not IVsHierarchy items: Solution
    /// Explorer shows them through an attached collection, and what they do (open, context menu)
    /// is implemented by the patterns below.
    /// </summary>
    internal abstract class DiskItem :
        ITreeDisplayItem,
        ITreeDisplayItemWithImages,
        IInteractionPatternProvider,
        IInvocationPattern,
        IContextMenuPattern,
        ISupportDisposalNotification,
        INotifyPropertyChanged
    {
        protected DiskItem(DiskTree tree, string fullPath, string text)
        {
            Tree = tree;
            FullPath = fullPath;
            Text = text;
        }

        public DiskTree Tree { get; }

        public string FullPath { get; }

        public abstract bool IsFolder { get; }

        public bool IsDisposed { get; private set; }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Text { get; }

        public virtual string ToolTipText => FullPath;

        public string StateToolTipText => string.Empty;

        public object ToolTipContent => ToolTipText;

        public FontWeight FontWeight => FontWeights.Normal;

        public FontStyle FontStyle => FontStyles.Normal;

        public bool IsCut => false;

        public abstract ImageMoniker IconMoniker { get; }

        public virtual ImageMoniker ExpandedIconMoniker => IconMoniker;

        public ImageMoniker OverlayIconMoniker => default;

        public ImageMoniker StateIconMoniker => default;

        public bool CanPreview => false;

        public IInvocationController InvocationController => DiskItemControllers.Instance;

        public IContextMenuController ContextMenuController => DiskItemControllers.Instance;

        public TPattern GetPattern<TPattern>() where TPattern : class => this as TPattern;

        public virtual void Dispose()
        {
            if (!IsDisposed)
            {
                IsDisposed = true;
                OnPropertyChanged(nameof(IsDisposed));
            }
        }

        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public override string ToString() => FullPath;
    }

    internal sealed class DiskFileItem : DiskItem
    {
        private ImageMoniker? _icon;

        public DiskFileItem(DiskTree tree, string fullPath)
            : base(tree, fullPath, Path.GetFileName(fullPath))
        {
        }

        public override bool IsFolder => false;

        public override ImageMoniker IconMoniker
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (_icon == null)
                {
                    var images = Package.GetGlobalService(typeof(SVsImageService)) as IVsImageService2;
                    var icon = images?.GetImageMonikerForFile(FullPath) ?? default;
                    _icon = icon.Guid == Guid.Empty ? KnownMonikers.Document : icon;
                }

                return _icon.Value;
            }
        }
    }

    /// <summary>
    /// A folder lists its entries the first time Solution Explorer asks for them (when it is
    /// expanded), and from then on is kept in sync with the disk by <see cref="DiskTree"/>.
    /// It is also the attached collection that holds its children.
    /// </summary>
    internal sealed class DiskFolderItem : DiskItem, IAttachedCollectionSource
    {
        private readonly ObservableCollection<DiskItem> _children = new ObservableCollection<DiskItem>();
        private readonly ImageMoniker _icon;
        private readonly ImageMoniker _expandedIcon;
        private bool _loaded;
        private bool _hasItems;

        public DiskFolderItem(DiskTree tree, string fullPath, string text = null, ImageMoniker? icon = null)
            : base(tree, fullPath, text ?? Path.GetFileName(fullPath))
        {
            _icon = icon ?? KnownMonikers.FolderClosed;
            _expandedIcon = icon ?? KnownMonikers.FolderOpened;
            _hasItems = DiskTree.HasEntries(fullPath);
        }

        public override bool IsFolder => true;

        public override ImageMoniker IconMoniker => _icon;

        public override ImageMoniker ExpandedIconMoniker => _expandedIcon;

        public object SourceItem => this;

        public bool HasItems => _loaded ? _children.Count > 0 : _hasItems;

        public IEnumerable Items
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!_loaded && !IsDisposed)
                {
                    _loaded = true;
                    Tree.OnFolderLoaded(this);
                    Refresh();
                }

                return _children;
            }
        }

        public bool IsLoaded => _loaded;

        public IEnumerable<DiskItem> Children => _children;

        /// <summary>
        /// Reads the folder again and updates the children in place, keeping the items that are
        /// still there (and so their expansion state). An unloaded folder only updates whether it
        /// has entries, for the expander arrow.
        /// </summary>
        public void Refresh()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (IsDisposed)
            {
                return;
            }

            if (!_loaded)
            {
                SetHasItems(DiskTree.HasEntries(FullPath));
                return;
            }

            var hadItems = HasItems;
            var existing = _children.ToDictionary(c => Key(c.FullPath, c.IsFolder), StringComparer.OrdinalIgnoreCase);
            var desired = DiskTree.ReadEntries(FullPath)
                .Select(e => existing.TryGetValue(Key(e.Path, e.IsFolder), out var item)
                    ? item
                    : e.IsFolder ? (DiskItem)Tree.CreateFolder(e.Path) : new DiskFileItem(Tree, e.Path))
                .ToList();

            var keep = new HashSet<DiskItem>(desired);
            for (var i = _children.Count - 1; i >= 0; i--)
            {
                if (!keep.Contains(_children[i]))
                {
                    var removed = _children[i];
                    _children.RemoveAt(i);
                    Tree.Release(removed);
                }
            }

            for (var i = 0; i < desired.Count; i++)
            {
                if (i < _children.Count && ReferenceEquals(_children[i], desired[i]))
                {
                    continue;
                }

                var index = _children.IndexOf(desired[i]);
                if (index >= 0)
                {
                    _children.Move(index, i);
                }
                else
                {
                    _children.Insert(i, desired[i]);
                }
            }

            if (hadItems != HasItems)
            {
                OnPropertyChanged(nameof(HasItems));
            }
        }

        private void SetHasItems(bool value)
        {
            if (_hasItems != value)
            {
                _hasItems = value;
                OnPropertyChanged(nameof(HasItems));
            }
        }

        private static string Key(string path, bool isFolder) => (isFolder ? "d:" : "f:") + path;
    }
}
