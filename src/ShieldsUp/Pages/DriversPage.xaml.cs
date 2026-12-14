using System.Text;
using Microsoft.UI.Xaml.Media;
using ShieldsUp.Core.Services;
using static ShieldsUp.Core.Services.DriverCleanupService;

namespace ShieldsUp.Pages;

public sealed partial class DriversPage : Page
{
    private List<DriverPackageItem> _allDrivers = new();
    private DriverWuPolicyStatus _wuPolicy;
    private bool _busy;

    public DriversPage()
    {
        InitializeComponent();
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        await RefreshAllAsync();
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAllAsync();
    }

    private async Task RefreshAllAsync()
    {
        if (_busy) return;
        _busy = true;
        RefreshBtn.IsEnabled = false;
        SummaryText.Text = "Scanning Driver Store…";
        try
        {
            var policyTask = Task.Run(GetWuPolicyStatus);
            var driversTask = Task.Run(ListDrivers);
            await Task.WhenAll(policyTask, driversTask);

            _wuPolicy = policyTask.Result;
            _allDrivers = driversTask.Result;

            ApplyWuPolicyUi(_wuPolicy);
            ApplyFilter();
        }
        catch (Exception ex)
        {
            SummaryText.Text = $"Scan failed: {ex.Message}";
            await Helpers.Dialogs.Error($"Failed to enumerate Driver Store:\n{ex.Message}", "Drivers");
        }
        finally
        {
            RefreshBtn.IsEnabled = true;
            _busy = false;
        }
    }

    private void ApplyWuPolicyUi(DriverWuPolicyStatus status)
    {
        if (status == null) return;

        ExcludeWuStatusText.Text = status.ExcludeWuEvidence;
        ExcludeWuStatusText.Foreground = status.ExcludeWuDrivers
            ? new SolidColorBrush(Microsoft.UI.Colors.ForestGreen)
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xB2, 0x6A, 0x00));
        ExcludeWuToggleBtn.Content = status.ExcludeWuDrivers ? "Restore WU Drivers" : "Block WU Drivers";

        AutoInstallStatusText.Text = status.AutoDeviceInstallEvidence;
        AutoInstallStatusText.Foreground = status.AutoDeviceInstallOff
            ? new SolidColorBrush(Microsoft.UI.Colors.ForestGreen)
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xB2, 0x6A, 0x00));
        AutoInstallToggleBtn.Content = status.AutoDeviceInstallOff ? "Restore Auto-Install" : "Turn Off Auto-Install";
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        string q = (SearchBox?.Text ?? "").Trim();
        bool unusedOnly = UnusedOnlyCheck?.IsChecked == true;

        IEnumerable<DriverPackageItem> filtered = _allDrivers;
        if (unusedOnly)
            filtered = filtered.Where(d => d.SafetyTier == DriverSafetyTier.Unused);

        if (!string.IsNullOrEmpty(q))
        {
            filtered = filtered.Where(d =>
                d.PublishedName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.OriginalName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.ProviderName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.ClassName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.DriverVersion.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                d.Devices.Any(dev =>
                    dev.Description.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    dev.InstanceId.Contains(q, StringComparison.OrdinalIgnoreCase)));
        }

        var list = filtered.ToList();
        DriversGrid.ItemsSource = list;

        int totalUnused = _allDrivers.Count(d => d.SafetyTier == DriverSafetyTier.Unused);
        int totalInUse = _allDrivers.Count - totalUnused;
        int totalProtected = _allDrivers.Count(d => d.SafetyTier == DriverSafetyTier.Critical);
        SummaryText.Text = list.Count == _allDrivers.Count
            ? $"{_allDrivers.Count} package(s) · {totalUnused} unused/disconnected · {totalInUse} in use ({totalProtected} protected)"
            : $"Showing {list.Count} of {_allDrivers.Count} package(s) · {totalUnused} unused/disconnected · {totalInUse} in use";

        UpdateSelectionButtons();
    }

    private void DriversGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectionButtons();
        if (!_busy)
        {
            var sel = DriversGrid.SelectedItem as DriverPackageItem;
            ActionStatusText.Text = sel switch
            {
                null => "",
                { SafetyTier: DriverSafetyTier.Critical } =>
                    $"In use by {sel.ProtectedRole} hardware — protected from batch uninstall.",
                { SafetyTier: DriverSafetyTier.ActivePeripheral } =>
                    $"Currently in use by {sel.ActiveCount} active device(s).",
                { GhostCount: > 0 } =>
                    $"Disconnected leftover ({sel.GhostCount} not connected) — safe to remove.",
                _ => "Unused Driver Store leftover — safe to remove."
            };
        }
    }

    private void UpdateSelectionButtons()
    {
        var sel = DriversGrid.SelectedItem as DriverPackageItem;
        UninstallSelectedBtn.IsEnabled = !_busy && sel != null;
        UninstallProviderBtn.IsEnabled = !_busy && sel != null && !string.IsNullOrWhiteSpace(sel.ProviderName);
        if (sel != null && !string.IsNullOrWhiteSpace(sel.ProviderName))
        {
            int provCount = _allDrivers.Count(d =>
                string.Equals(d.ProviderName, sel.ProviderName, StringComparison.OrdinalIgnoreCase) &&
                d.SafetyTier != DriverSafetyTier.Critical);
            UninstallProviderBtn.Content = $"Uninstall Safe by \"{TrimLabel(sel.ProviderName, 20)}\" ({provCount})";
            UninstallProviderBtn.IsEnabled = !_busy && provCount > 0;
        }
        else
        {
            UninstallProviderBtn.Content = "Uninstall All by Provider…";
        }
    }

    // ── Uninstall single package ────────────────────────────────────────────

    private async void UninstallSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || DriversGrid.SelectedItem is not DriverPackageItem pkg) return;

        var msg = new StringBuilder();
        if (pkg.SafetyTier == DriverSafetyTier.Critical)
        {
            msg.AppendLine($"This driver is currently in use by your {pkg.ProtectedRole} hardware.");
            msg.AppendLine(pkg.SafetyReason);
            msg.AppendLine();
        }
        else if (pkg.SafetyTier == DriverSafetyTier.ActivePeripheral)
        {
            msg.AppendLine(pkg.SafetyReason);
            msg.AppendLine();
        }

        msg.AppendLine($"Package:   {pkg.PublishedName} ({pkg.OriginalName})");
        msg.AppendLine($"Provider:  {pkg.ProviderName}");
        msg.AppendLine($"Class:     {pkg.ClassName}");
        msg.AppendLine($"Version:   {pkg.DriverVersion}");
        msg.AppendLine($"Devices:   {pkg.ActiveCount} in use, {pkg.GhostCount} disconnected");
        if (pkg.Devices.Count > 0)
        {
            foreach (var d in pkg.Devices.Take(6))
                msg.AppendLine($"  • [{d.Status}] {(string.IsNullOrWhiteSpace(d.Description) ? d.InstanceId : d.Description)}");
            if (pkg.Devices.Count > 6)
                msg.AppendLine($"  … and {pkg.Devices.Count - 6} more");
        }
        msg.AppendLine();
        msg.Append("Shields Up will back up this driver package first, remove its bound/disconnected device entries, and delete it from the Driver Store.");

        string title = pkg.SafetyTier == DriverSafetyTier.Critical
            ? $"⚠ Driver Currently In Use ({pkg.ProtectedRole})"
            : "Uninstall Driver Package";
        string yesLabel = pkg.SafetyTier == DriverSafetyTier.Critical
            ? "Backup & Uninstall Anyway"
            : "Backup & Uninstall";

        if (!await Helpers.Dialogs.Confirm(msg.ToString(), title, yes: yesLabel, no: "Cancel", defaultIsPrimary: false))
            return;

        _busy = true;
        UpdateSelectionButtons();
        ActionStatusText.Text = $"Backing up and removing {pkg.PublishedName}…";
        try
        {
            var result = await Task.Run(() => RemoveDriver(pkg, backupFirst: true));
            ActionStatusText.Text = result.Message;
            if (result.Success)
                await Helpers.Dialogs.Inform(result.Message, "Driver Removed");
            else
                await Helpers.Dialogs.Error(result.Message, "Uninstall Failed");
        }
        finally
        {
            _busy = false;
        }

        await RefreshAllAsync();
    }

    // ── Uninstall all non-critical packages by provider ─────────────────────

    private async void UninstallProviderBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || DriversGrid.SelectedItem is not DriverPackageItem sel) return;
        if (string.IsNullOrWhiteSpace(sel.ProviderName)) return;

        var provider = sel.ProviderName;
        var allByProv = _allDrivers
            .Where(d => string.Equals(d.ProviderName, provider, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var targets = allByProv.Where(d => d.SafetyTier != DriverSafetyTier.Critical).ToList();
        var skippedCritical = allByProv.Where(d => d.SafetyTier == DriverSafetyTier.Critical).ToList();

        if (targets.Count == 0)
        {
            await Helpers.Dialogs.Inform(
                $"All {allByProv.Count} package(s) from \"{provider}\" are currently in use by core hardware and are protected from batch removal.",
                "In-Use Core Hardware Drivers");
            return;
        }

        var msg = new StringBuilder();
        msg.AppendLine($"Uninstall {targets.Count} driver package(s) from \"{provider}\":");
        msg.AppendLine();
        foreach (var t in targets.Take(12))
            msg.AppendLine($"• {t.PublishedName} ({t.OriginalName}) — {t.ClassName} · {t.DriverVersion} [{t.SafetyLabel}]");
        if (targets.Count > 12)
            msg.AppendLine($"… and {targets.Count - 12} more");
        if (skippedCritical.Count > 0)
        {
            msg.AppendLine();
            msg.AppendLine($"Skipping {skippedCritical.Count} in-use core hardware package(s) for safety.");
        }
        msg.AppendLine();
        msg.Append("Each package is exported to %ProgramData%\\ShieldsUp\\driver-backups before deletion.");

        if (!await Helpers.Dialogs.Confirm(msg.ToString(), $"Uninstall \"{provider}\" Drivers",
                yes: $"Backup & Uninstall ({targets.Count})", no: "Cancel", defaultIsPrimary: false))
            return;

        _busy = true;
        UpdateSelectionButtons();
        var results = new List<DriverRemovalResult>();
        try
        {
            foreach (var t in targets)
            {
                ActionStatusText.Text = $"Removing {t.PublishedName} ({t.OriginalName})…";
                var r = await Task.Run(() => RemoveDriver(t, backupFirst: true));
                results.Add(r);
            }
        }
        finally
        {
            _busy = false;
        }

        int ok = results.Count(r => r.Success);
        int fail = results.Count - ok;
        var summary = new StringBuilder();
        summary.AppendLine($"Removed {ok} of {results.Count} package(s) from \"{provider}\".");
        if (fail > 0)
        {
            summary.AppendLine();
            foreach (var r in results.Where(r => !r.Success))
                summary.AppendLine($"• {r.PublishedName}: {r.Message}");
        }
        if (ok > 0 && _wuPolicy is { ExcludeWuDrivers: false })
        {
            summary.AppendLine();
            summary.Append("Tip: Enable \"Do not include drivers with Windows Updates\" above so Windows Update does not reinstall these drivers.");
        }

        ActionStatusText.Text = $"Removed {ok}/{results.Count} package(s) from {provider}.";
        if (fail == 0)
            await Helpers.Dialogs.Inform(summary.ToString(), "Provider Drivers Removed");
        else
            await Helpers.Dialogs.Error(summary.ToString(), "Partial Removal");

        await RefreshAllAsync();
    }

    // ── Restore from backup ─────────────────────────────────────────────────

    private async void RestoreBackupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var backups = await Task.Run(ListBackups);
        if (backups.Count == 0)
        {
            await Helpers.Dialogs.Inform(
                "No driver backups found yet under %ProgramData%\\ShieldsUp\\driver-backups.\n\nShields Up automatically saves a backup whenever you uninstall a driver package here.",
                "Restore Driver Backup");
            return;
        }

        var listView = new ListView
        {
            ItemsSource = backups,
            DisplayMemberPath = nameof(DriverBackupEntry.DisplayLabel),
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320,
            SelectedIndex = 0
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 480 };
        panel.Children.Add(new TextBlock
        {
            Text = "Select a backed-up driver package to reinstall into the Windows Driver Store:",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(listView);

        var dlg = new ContentDialog
        {
            Title = "Restore Driver from Backup",
            Content = panel,
            PrimaryButtonText = "Restore Selected",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (listView.SelectedItem is not DriverBackupEntry chosen) return;

        _busy = true;
        UpdateSelectionButtons();
        ActionStatusText.Text = $"Restoring {chosen.OriginalName}…";
        try
        {
            var res = await Task.Run(() => RestoreBackup(chosen));
            ActionStatusText.Text = res.Message;
            if (res.Success)
                await Helpers.Dialogs.Inform(res.Message, "Driver Restored");
            else
                await Helpers.Dialogs.Error(res.Message, "Restore Failed");
        }
        finally
        {
            _busy = false;
        }

        await RefreshAllAsync();
    }

    // ── Step 3a: WU policy toggles ──────────────────────────────────────────

    private async void ExcludeWuToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        bool currentlyOn = _wuPolicy?.ExcludeWuDrivers == true;
        string prompt = currentlyOn
            ? "Restore Windows Update driver inclusion to its previous setting?\n\nWindows Update will resume offering vendor drivers during updates."
            : "Set ExcludeWUDriversInQualityUpdate = 1 (Windows Update policy)?\n\nWindows Update will stop installing third-party drivers automatically. Your previous registry value is snapshotted so you can restore it anytime.";

        if (!await Helpers.Dialogs.Confirm(prompt,
                currentlyOn ? "Restore WU Driver Updates" : "Block WU Driver Updates",
                yes: currentlyOn ? "Restore" : "Block WU Drivers",
                no: "Cancel"))
            return;

        var errs = await Task.Run(() => SetExcludeWuDrivers(!currentlyOn));
        if (errs.Count > 0)
            await Helpers.Dialogs.Error(string.Join("\n", errs), "Registry Update Failed");

        _wuPolicy = await Task.Run(GetWuPolicyStatus);
        ApplyWuPolicyUi(_wuPolicy);
    }

    private async void AutoInstallToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        bool currentlyOff = _wuPolicy?.AutoDeviceInstallOff == true;
        string prompt = currentlyOff
            ? "Re-enable automatic device driver downloads (SearchOrderConfig restored)?\n\nWindows will automatically fetch drivers from Windows Update when you plug in new hardware."
            : "Turn off automatic device driver downloads (SearchOrderConfig = 0 — same as Device Installation Settings → No)?\n\nWindows will stop silently downloading vendor drivers when devices connect. Reversible anytime.";

        if (!await Helpers.Dialogs.Confirm(prompt,
                currentlyOff ? "Restore Auto Device Install" : "Turn Off Auto Device Install",
                yes: currentlyOff ? "Restore" : "Turn Off",
                no: "Cancel"))
            return;

        var errs = await Task.Run(() => SetAutoDeviceInstallOff(!currentlyOff));
        if (errs.Count > 0)
            await Helpers.Dialogs.Error(string.Join("\n", errs), "Registry Update Failed");

        _wuPolicy = await Task.Run(GetWuPolicyStatus);
        ApplyWuPolicyUi(_wuPolicy);
    }

    // ── Step 3b: Per-driver WU hide/unhide dialog (built-in wushowhide) ────

    private async void ScanWuDriversBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ScanWuDriversBtn.IsEnabled = false;
        ActionStatusText.Text = "Scanning Windows Update catalog for pending driver updates…";
        try
        {
            var (items, error) = await Task.Run(ScanPendingWuDrivers);
            ActionStatusText.Text = "";

            if (!string.IsNullOrEmpty(error))
            {
                await Helpers.Dialogs.Error(error, "Windows Update Driver Scan");
                return;
            }

            if (items.Count == 0)
            {
                await Helpers.Dialogs.Inform(
                    "Windows Update currently has no pending or hidden driver updates in its catalog.\n\n" +
                    "Note: Windows Update can only hide updates it currently offers. To block future driver reinstalls proactively, enable \"Do not include drivers with Windows Updates\" above.",
                    "No Pending WU Driver Updates");
                return;
            }

            await ShowWuDriverManagerDialogAsync(items);
        }
        finally
        {
            ScanWuDriversBtn.IsEnabled = true;
        }
    }

    private async Task ShowWuDriverManagerDialogAsync(List<WuDriverUpdateItem> items)
    {
        var statusNote = new TextBlock
        {
            Text = "Select a driver update and click Hide so Windows Update stops offering it, or Unhide to allow it again.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        };

        var listView = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            MaxHeight = 320
        };
        void ReloadLabels()
        {
            int idx = listView.SelectedIndex;
            listView.ItemsSource = items.Select(i => $"[{i.StateLabel}]  {i.Title}").ToList();
            if (idx >= 0 && idx < items.Count) listView.SelectedIndex = idx;
            else if (items.Count > 0) listView.SelectedIndex = 0;
        }
        ReloadLabels();

        var feedback = new TextBlock { Text = "", FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var hideBtn = new Button { Content = "Hide Selected" };
        var unhideBtn = new Button { Content = "Unhide Selected" };

        async Task ToggleSelectedAsync(bool hide)
        {
            int idx = listView.SelectedIndex;
            if (idx < 0 || idx >= items.Count) return;
            var target = items[idx];
            hideBtn.IsEnabled = false;
            unhideBtn.IsEnabled = false;
            feedback.Text = $"{(hide ? "Hiding" : "Unhiding")} \"{target.Title}\"…";
            try
            {
                var (ok, err) = await Task.Run(() => SetWuDriverHidden(target.UpdateId, hide));
                if (ok)
                {
                    target.IsHidden = hide;
                    ReloadLabels();
                    feedback.Text = $"{(hide ? "Hidden" : "Unhidden")}: {target.Title}";
                }
                else
                {
                    feedback.Text = $"Failed: {err}";
                }
            }
            finally
            {
                hideBtn.IsEnabled = true;
                unhideBtn.IsEnabled = true;
            }
        }

        hideBtn.Click += async (_, _) => await ToggleSelectedAsync(hide: true);
        unhideBtn.Click += async (_, _) => await ToggleSelectedAsync(hide: false);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(hideBtn);
        btnRow.Children.Add(unhideBtn);

        var panel = new StackPanel { Spacing = 10, MinWidth = 520 };
        panel.Children.Add(statusNote);
        panel.Children.Add(listView);
        panel.Children.Add(btnRow);
        panel.Children.Add(feedback);

        var dlg = new ContentDialog
        {
            Title = $"Windows Update Driver Updates ({items.Count})",
            Content = panel,
            CloseButtonText = "Done",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        await dlg.ShowAsync();
    }

    private static string TrimLabel(string text, int max) =>
        text.Length <= max ? text : text.Substring(0, max - 1) + "…";
}
