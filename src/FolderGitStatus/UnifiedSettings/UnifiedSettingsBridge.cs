using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities.UnifiedSettings;
using ISettingsManager = Microsoft.VisualStudio.Utilities.UnifiedSettings.ISettingsManager;
using Task = System.Threading.Tasks.Task;

namespace FolderGitStatus
{
    /// <summary>
    /// Keeps <see cref="OptionsPage"/> in step with the settings registered in UnifiedSettings\registration.json,
    /// shown in Tools > Options of Visual Studio 2026. The page object stays the model the rest of
    /// the extension reads; its legacy dialog is only used where Unified Settings is not active.
    /// </summary>
    internal sealed class UnifiedSettingsBridge : IDisposable
    {
        private const string SettingsCollection = "FolderGitStatus";
        private const string MigratedProperty = "MigratedToUnifiedSettings";

        /// <summary>
        /// Where the legacy options page saved its values (DialogPage.SettingsRegistryPath), each as
        /// the invariant string of its type converter.
        /// </summary>
        private static readonly string LegacyCollection = "DialogPage\\" + typeof(OptionsPage).FullName;

        /// <summary>
        /// Marks this extension's own writes, so the change notification they cause is ignored.
        /// </summary>
        private static readonly Guid EventSource = new Guid("5C1E3B7A-2F4D-4B8E-9A61-3D7E2C9F0B14");

        private static readonly Setting[] Settings =
        {
            Setting.Bool("folderGitStatus.general.enabled", o => o.Enabled, (o, v) => o.Enabled = v),
            Setting.Bool("folderGitStatus.general.colorizeFiles", o => o.ColorizeFiles, (o, v) => o.ColorizeFiles = v),
            Setting.Bool("folderGitStatus.general.bold", o => o.UseBold, (o, v) => o.UseBold = v),
            Setting.String("folderGitStatus.general.badge", o => o.Badge.ToString(),
                (o, v) => o.Badge = Enum.TryParse<BadgeStyle>(v, ignoreCase: true, out var badge) ? badge : BadgeStyle.None),
            Setting.Bool("folderGitStatus.general.summaryTooltip", o => o.ShowTooltip, (o, v) => o.ShowTooltip = v),
            Setting.Bool("folderGitStatus.general.italicStaged", o => o.ItalicStaged, (o, v) => o.ItalicStaged = v),
            Setting.Bool("folderGitStatus.general.dimIgnoredItems", o => o.DimIgnoredItems, (o, v) => o.DimIgnoredItems = v),
            Setting.String("folderGitStatus.colors.modified", o => ColorText.Format(o.ModifiedColor),
                (o, v) => o.ModifiedColor = ColorText.Parse(v) ?? OptionsPage.DefaultModifiedColor),
            Setting.String("folderGitStatus.colors.added", o => ColorText.Format(o.AddedColor),
                (o, v) => o.AddedColor = ColorText.Parse(v) ?? OptionsPage.DefaultAddedColor),
            Setting.String("folderGitStatus.colors.conflict", o => ColorText.Format(o.ConflictColor),
                (o, v) => o.ConflictColor = ColorText.Parse(v) ?? OptionsPage.DefaultConflictColor),
            Setting.Int("folderGitStatus.colors.committedOpacity", o => o.CommittedOpacity, (o, v) => o.CommittedOpacity = v),
            Setting.Bool("folderGitStatus.branch.showBranchChanges", o => o.ShowBranchChanges, (o, v) => o.ShowBranchChanges = v),
            Setting.String("folderGitStatus.branch.baseBranch", o => o.BaseBranch ?? string.Empty, (o, v) => o.BaseBranch = v),
            Setting.Bool("folderGitStatus.filesOnDisk.showFilesOnDisk", o => o.ShowFilesOnDisk, (o, v) => o.ShowFilesOnDisk = v),
            Setting.String("folderGitStatus.advanced.gitExecutable", o => o.GitExecutable ?? string.Empty, (o, v) => o.GitExecutable = v),
            Setting.Int("folderGitStatus.advanced.gitTimeoutSeconds", o => o.GitTimeoutSeconds, (o, v) => o.GitTimeoutSeconds = v),
            Setting.String("folderGitStatus.advanced.ignoredFolders", o => o.IgnoredFolders ?? string.Empty, (o, v) => o.IgnoredFolders = v),
            Setting.Bool("folderGitStatus.advanced.diagnosticLog", o => o.Diagnostics, (o, v) => o.Diagnostics = v),
        };

        private readonly OptionsPage _options;
        private readonly ISettingsManager _manager;
        private readonly JoinableTaskFactory _uiThread;
        private IDisposable _subscription;

        private UnifiedSettingsBridge(OptionsPage options, ISettingsManager manager, JoinableTaskFactory uiThread)
        {
            _options = options;
            _manager = manager;
            _uiThread = uiThread;
        }

        /// <summary>
        /// Loads the options from Unified Settings and follows their changes. Returns null where
        /// Unified Settings is not available or not active (Visual Studio 2022 without it): there
        /// the legacy options page keeps working as before.
        /// </summary>
        public static async System.Threading.Tasks.Task<UnifiedSettingsBridge> CreateAsync(AsyncPackage package, OptionsPage options, CancellationToken cancellationToken)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            if (!(await package.GetServiceAsync(typeof(SVsUnifiedSettingsManager)) is ISettingsManager manager))
            {
                Log.Write("Unified Settings not available; using the legacy options page");
                return null;
            }

            var reader = manager.GetReader();
            var probe = reader.GetValue(Settings[0].Moniker, Settings[0].Type, SettingReadOptions.NoRequirements);
            if (probe.Outcome != SettingRetrievalOutcome.Success)
            {
                Log.Write($"Unified Settings not in use ({probe.Outcome}: {probe.Message}); using the legacy options page");
                return null;
            }

            var bridge = new UnifiedSettingsBridge(options, manager, package.JoinableTaskFactory);
            bridge.MigrateOnce(package);
            bridge.Load(reader);
            bridge._subscription = reader.SubscribeToChanges(bridge.OnChanged, Settings.Select(s => s.Moniker).ToArray());
            return bridge;
        }

        /// <summary>
        /// Saves to Unified Settings the options changed outside it (by the toolbar buttons).
        /// Only the values that differ are written, so the others stay at their defaults.
        /// </summary>
        public void Write()
        {
            var reader = _manager.GetReader();
            var writer = _manager.GetWriter("Folder Git Status", EventSource);
            var changed = 0;
            foreach (var setting in Settings)
            {
                var value = setting.Get(_options);
                var current = reader.GetValue(setting.Moniker, setting.Type, SettingReadOptions.NoRequirements);
                if (current.Outcome != SettingRetrievalOutcome.Success || !Equals(Normalize(current.Value, setting.Type), value))
                {
                    Enqueue(writer, setting, value);
                    changed++;
                }
            }

            if (changed > 0)
            {
                var result = writer.RequestCommit("Folder Git Status");
                Log.Debug($"Unified Settings: {changed} value(s) saved ({result.Outcome})");
            }
        }

        /// <summary>
        /// The color picker of a color setting, as on the legacy options page (Unified Settings has
        /// no color editor). The chosen color is saved as #RRGGBB and shows up in the setting's box.
        /// </summary>
        public void ChooseColor(string moniker)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var setting = Settings.FirstOrDefault(s => s.Moniker == moniker && s.Type == typeof(string) && moniker.StartsWith("folderGitStatus.colors.", StringComparison.Ordinal));
            if (setting == null)
            {
                return;
            }

            var current = ColorText.Parse((string)setting.Get(_options)) ?? System.Drawing.Color.Black;
            using (var dialog = new System.Windows.Forms.ColorDialog
            {
                Color = current,
                FullOpen = true,
                AnyColor = true,
                CustomColors = new[] { _options.ModifiedColor, _options.AddedColor, _options.ConflictColor }
                    .Select(c => c.R | (c.G << 8) | (c.B << 16)).ToArray(),
            })
            {
                if (dialog.ShowDialog(new DialogOwner()) != System.Windows.Forms.DialogResult.OK)
                {
                    return;
                }

                // Keeps the alpha of the current color: the picker has none.
                var chosen = System.Drawing.Color.FromArgb(current.A, dialog.Color);
                setting.Set(_options, ColorText.Format(chosen));
                Log.Write($"Unified Settings: {moniker} = {ColorText.Format(chosen)} (color picker)");
                _options.ApplyChanges();
            }
        }

        /// <summary>
        /// The window Visual Studio uses as the owner of modal dialogs (the Options window when it is open).
        /// </summary>
        private sealed class DialogOwner : System.Windows.Forms.IWin32Window
        {
            public IntPtr Handle
            {
                get
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    var shell = Package.GetGlobalService(typeof(Microsoft.VisualStudio.Shell.Interop.SVsUIShell)) as Microsoft.VisualStudio.Shell.Interop.IVsUIShell;
                    return shell != null && Microsoft.VisualStudio.ErrorHandler.Succeeded(shell.GetDialogOwnerHwnd(out var hwnd)) ? hwnd : IntPtr.Zero;
                }
            }
        }

        public void Dispose() => Interlocked.Exchange(ref _subscription, null)?.Dispose();

        /// <summary>
        /// The first time Unified Settings is used, the values saved by the legacy options page are
        /// copied to it, so nothing set before is lost. Done once: afterwards Unified Settings is the
        /// only place the options are kept. They are read from the registry here, because with
        /// Unified Settings active the page no longer loads them.
        /// </summary>
        private void MigrateOnce(IServiceProvider serviceProvider)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var store = new ShellSettingsManager(serviceProvider).GetWritableSettingsStore(SettingsScope.UserSettings);
            if (store.CollectionExists(SettingsCollection) && store.GetBoolean(SettingsCollection, MigratedProperty, false))
            {
                return;
            }

            var defaults = new OptionsPage();
            var legacy = ReadLegacyPage(store);
            var reader = _manager.GetReader();
            var writer = _manager.GetWriter("Folder Git Status migration", EventSource);
            var migrated = new List<string>();
            foreach (var setting in Settings)
            {
                // Only where the legacy value was changed and the Unified Settings one was not (it may
                // have been set already, e.g. on another machine through settings sync).
                var value = setting.Get(legacy);
                var defaultValue = setting.Get(defaults);
                var current = reader.GetValue(setting.Moniker, setting.Type, SettingReadOptions.NoRequirements);
                var unchanged = current.Outcome != SettingRetrievalOutcome.Success || Equals(Normalize(current.Value, setting.Type), defaultValue);
                if (!Equals(value, defaultValue) && unchanged)
                {
                    Enqueue(writer, setting, value);
                    migrated.Add(setting.Moniker);
                }
            }

            if (migrated.Count > 0)
            {
                var result = writer.RequestCommit("Folder Git Status: options of the legacy page");
                Log.Write($"Unified Settings: migrated {migrated.Count} option(s) from the legacy page ({result.Outcome}): {string.Join(", ", migrated)}");
            }
            else
            {
                Log.Write("Unified Settings: no option of the legacy page to migrate");
            }

            store.CreateCollection(SettingsCollection);
            store.SetBoolean(SettingsCollection, MigratedProperty, true);
        }

        private static OptionsPage ReadLegacyPage(SettingsStore store)
        {
            var page = new OptionsPage();
            if (!store.CollectionExists(LegacyCollection))
            {
                return page;
            }

            foreach (PropertyDescriptor property in TypeDescriptor.GetProperties(page))
            {
                if (property.IsReadOnly || !store.PropertyExists(LegacyCollection, property.Name))
                {
                    continue;
                }

                try
                {
                    var text = store.GetPropertyType(LegacyCollection, property.Name) == SettingsType.String
                        ? store.GetString(LegacyCollection, property.Name)
                        : store.GetInt64(LegacyCollection, property.Name).ToString(CultureInfo.InvariantCulture);
                    property.SetValue(page, property.Converter.ConvertFromInvariantString(text));
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    Log.Write($"Unified Settings: legacy option {property.Name} not migrated: {ex.Message}");
                }
            }

            return page;
        }

        private void Load(ISettingsReader reader)
        {
            foreach (var setting in Settings)
            {
                var result = reader.GetValue(setting.Moniker, setting.Type, SettingReadOptions.NoRequirements);
                if (result.Outcome == SettingRetrievalOutcome.Success)
                {
                    setting.Set(_options, Normalize(result.Value, setting.Type));
                }
                else
                {
                    Log.Debug($"Unified Settings: cannot read {setting.Moniker} ({result.Outcome}: {result.Message})");
                }
            }
        }

        /// <summary>
        /// A setting changed in Tools > Options (or in settings.json): the page is reloaded and the
        /// extension notified, as when the legacy dialog is closed with OK.
        /// </summary>
        private void OnChanged(SettingsUpdate update)
        {
            if (update.EventSource == EventSource)
            {
                return;
            }

            _uiThread.RunAsync(async () =>
            {
                await _uiThread.SwitchToMainThreadAsync();
                if (_subscription == null)
                {
                    return;
                }

                Load(_manager.GetReader());
                Log.Write($"Unified Settings changed: {string.Join(", ", update.ChangedSettingMonikers ?? new HashSet<string>())}");
                _options.NotifyApplied();
            }).Task.FileAndForget("FolderGitStatus/UnifiedSettingsChanged");
        }

        private static void Enqueue(ISettingsWriter writer, Setting setting, object value)
        {
            switch (value)
            {
                case bool b: writer.EnqueueChange(setting.Moniker, b); break;
                case int i: writer.EnqueueChange(setting.Moniker, i); break;
                default: writer.EnqueueChange(setting.Moniker, (string)value ?? string.Empty); break;
            }
        }

        /// <summary>
        /// The service that gives the ISettingsManager. Its type is in an assembly the public SDK
        /// does not ship (Microsoft.Internal.VisualStudio.Interop), so it is declared with the same GUID.
        /// </summary>
        [Guid("e3684f31-344e-42ea-9047-b620fdc7ac25")]
        private interface SVsUnifiedSettingsManager
        {
        }

        private static object Normalize(object value, Type type) =>
            value == null ? null : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);

        private sealed class Setting
        {
            private Setting(string moniker, Type type, Func<OptionsPage, object> get, Action<OptionsPage, object> set)
            {
                Moniker = moniker;
                Type = type;
                Get = get;
                Set = set;
            }

            public string Moniker { get; }

            public Type Type { get; }

            public Func<OptionsPage, object> Get { get; }

            public Action<OptionsPage, object> Set { get; }

            public static Setting Bool(string moniker, Func<OptionsPage, bool> get, Action<OptionsPage, bool> set) =>
                new Setting(moniker, typeof(bool), o => get(o), (o, v) => set(o, (bool)v));

            public static Setting Int(string moniker, Func<OptionsPage, int> get, Action<OptionsPage, int> set) =>
                new Setting(moniker, typeof(int), o => get(o), (o, v) => set(o, (int)v));

            public static Setting String(string moniker, Func<OptionsPage, string> get, Action<OptionsPage, string> set) =>
                new Setting(moniker, typeof(string), o => get(o), (o, v) => set(o, (string)v ?? string.Empty));
        }
    }
}
