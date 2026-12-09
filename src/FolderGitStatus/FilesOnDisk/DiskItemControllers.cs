using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace FolderGitStatus
{
    /// <summary>
    /// Double-click/Enter and the context menu of the "Files on Disk" items. They are not
    /// IVsHierarchy items, so the selection service does not report them: while their context menu
    /// is open, <see cref="ContextItems"/> holds the items it was opened for, for the commands.
    /// </summary>
    internal sealed class DiskItemControllers : IInvocationController, IContextMenuController
    {
        public static readonly DiskItemControllers Instance = new DiskItemControllers();

        private static IReadOnlyList<DiskItem> _contextItems = Array.Empty<DiskItem>();

        /// <summary>
        /// The items the "Files on Disk" context menu was opened for; empty otherwise.
        /// </summary>
        public static IReadOnlyList<DiskItem> ContextItems => _contextItems;

        /// <summary>
        /// Opens the files. Folders are left to the tree, which expands or collapses them.
        /// </summary>
        public bool Invoke(IEnumerable<object> items, InputSource inputSource, bool preview)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var files = items.OfType<DiskFileItem>().ToList();
            foreach (var file in files)
            {
                Open(file.FullPath);
            }

            return files.Count > 0;
        }

        public static void Open(string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, path);
            }
            catch (Exception ex)
            {
                Log.Write($"Files on Disk: cannot open '{path}': {ex.Message}");
                VsShellUtilities.ShowMessageBox(ServiceProvider.GlobalProvider, ex.Message, "Open",
                    OLEMSGICON.OLEMSGICON_WARNING, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
            }
        }

        public bool ShowContextMenu(IEnumerable<object> items, Point location)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var selected = items.OfType<DiskItem>().ToList();
            if (selected.Count == 0 || !(Package.GetGlobalService(typeof(SVsUIShell)) is IVsUIShell shell))
            {
                return false;
            }

            _contextItems = selected;
            try
            {
                var menuGroup = PackageIds.CommandSet;
                var points = new[] { new POINTS { x = (short)location.X, y = (short)location.Y } };
                return ErrorHandler.Succeeded(shell.ShowContextMenu(0, ref menuGroup, (int)PackageIds.FilesOnDiskContextMenu, points, null));
            }
            finally
            {
                // The chosen command may run after the menu closes; the items are kept until then.
                ThreadHelper.JoinableTaskFactory.StartOnIdle(() => _contextItems = Array.Empty<DiskItem>())
                    .Task.FileAndForget("FolderGitStatus/FilesOnDiskContextMenu");
            }
        }
    }
}
