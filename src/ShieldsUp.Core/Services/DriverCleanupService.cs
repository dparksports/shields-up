using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ShieldsUp.Core.Helpers;

namespace ShieldsUp.Core.Services;

/// <summary>
/// Third-party Driver Store inventory, safe backup/uninstall/restore, and
/// Windows Update driver-reinstall controls.
///
/// Mirrors the full removal playbook without external tools:
///   1. Enumerate oem*.inf packages and all bound devices (connected AND
///      disconnected/hidden ghost devices) via System32\pnputil.exe.
///   2. Export the signed package to %ProgramData%\ShieldsUp\driver-backups
///      BEFORE deleting anything, so any removal can be undone offline.
///   3. Remove ghost/bound device nodes and purge oem#.inf from the Driver
///      Store (/delete-driver oem#.inf /uninstall /force), then re-check.
///   4. Prevent Windows Update from silently reinstalling removed drivers via
///      snapshotted reversible toggles (ExcludeWUDriversInQualityUpdate,
///      DriverSearching\SearchOrderConfig) and built-in WUA COM hide/unhide.
/// </summary>
public static class DriverCleanupService
{
    public enum DriverSafetyTier
    {
        Unused = 0,
        ActivePeripheral = 1,
        Critical = 2
    }

    public sealed record BoundDevice(string InstanceId, string Description, string Status)
    {
        public bool IsActive =>
            string.Equals(Status, "Started", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class DriverPackageItem
    {
        public string PublishedName { get; init; } = "";
        public string OriginalName { get; init; } = "";
        public string ProviderName { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string ClassGuid { get; init; } = "";
        public string DriverVersion { get; init; } = "";
        public string SignerName { get; init; } = "";
        public List<BoundDevice> Devices { get; init; } = new();

        public int ActiveCount => Devices.Count(d => d.IsActive);
        public int GhostCount => Devices.Count(d => !d.IsActive);
        public DriverSafetyTier SafetyTier { get; init; }
        public string ProtectedRole { get; init; } = "";
        public string SafetyReason { get; init; } = "";

        public string SafetyLabel => SafetyTier switch
        {
            DriverSafetyTier.Critical => string.IsNullOrEmpty(ProtectedRole)
                ? $"In use · Core ({ActiveCount})"
                : $"In use · {ProtectedRole}",
            DriverSafetyTier.ActivePeripheral => GhostCount > 0
                ? $"In use ({ActiveCount}, {GhostCount} off)"
                : $"In use ({ActiveCount})",
            _ => GhostCount > 0 ? $"Disconnected ({GhostCount})" : "Unused"
        };

        public string DevicesSummary
        {
            get
            {
                if (Devices.Count == 0) return "No bound devices (Driver Store leftover)";
                var names = Devices
                    .Select(d => string.IsNullOrWhiteSpace(d.Description) ? d.InstanceId : d.Description)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string head = string.Join("; ", names.Take(2));
                if (names.Count > 2) head += $" (+{names.Count - 2} more)";
                return head;
            }
        }

        public string DevicesTooltip
        {
            get
            {
                if (Devices.Count == 0)
                    return $"{PublishedName} ({OriginalName})\nNo bound devices in Device Manager.\n{SafetyReason}";
                var sb = new StringBuilder();
                sb.AppendLine($"{PublishedName} ({OriginalName}) — {SafetyReason}");
                foreach (var d in Devices.Take(12))
                    sb.AppendLine($"• [{d.Status}] {d.Description} ({d.InstanceId})");
                if (Devices.Count > 12)
                    sb.AppendLine($"… and {Devices.Count - 12} more");
                return sb.ToString().TrimEnd();
            }
        }
    }

    public sealed class DriverBackupEntry
    {
        public string FolderName { get; init; } = "";
        public string FolderPath { get; init; } = "";
        public string PublishedName { get; init; } = "";
        public string OriginalName { get; init; } = "";
        public string ProviderName { get; init; } = "";
        public string ClassName { get; init; } = "";
        public string DriverVersion { get; init; } = "";
        public string BackedUpAt { get; init; } = "";
        public int InfCount { get; init; }

        public string DisplayLabel =>
            $"{PublishedName} ({OriginalName}) — {ProviderName} · {DriverVersion}  [{BackedUpAt}]";
    }

    public sealed record DriverRemovalResult(
        string PublishedName,
        bool Success,
        string BackupPath,
        int RemovedDeviceNodes,
        string Message);

    public sealed record DriverWuPolicyStatus(
        bool ExcludeWuDrivers,
        string ExcludeWuEvidence,
        bool AutoDeviceInstallOff,
        string AutoDeviceInstallEvidence);

    public sealed class WuDriverUpdateItem
    {
        public string UpdateId { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public bool IsHidden { get; set; }
        public string StateLabel => IsHidden ? "Hidden ✓" : "Offered by WU";
    }

    // ── Pure validation & classification (unit-tested in ShieldsUpSelfTest) ──

    private static readonly Regex OemInfRegex =
        new(@"^oem\d+\.inf$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Strict check: only third-party oem&lt;digits&gt;.inf names are ever passed
    /// to pnputil /delete-driver or /export-driver. Rejects inbox INFs, paths,
    /// wildcards, and shell metacharacters.
    /// </summary>
    public static bool IsValidOemInfName(string name) =>
        !string.IsNullOrWhiteSpace(name) && OemInfRegex.IsMatch(name.Trim());

    /// <summary>Validates a PnP Device Instance ID before passing to pnputil /remove-device.</summary>
    public static bool IsValidInstanceId(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId)) return false;
        foreach (char c in instanceId)
        {
            if (char.IsControl(c) || c == '"' || c == '\'' || c == '|' || c == ';')
                return false;
        }
        return instanceId.Contains('\\');
    }

    // System-critical Setup Class GUIDs -> user-facing hardware role
    private static readonly Dictionary<string, (string Role, string Impact)> CriticalClassGuids = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{4d36e97d-e325-11ce-bfc1-08002be10318}"] = ("System", "uninstalling may destabilize Windows or affect boot"),
        ["{4d36e967-e325-11ce-bfc1-08002be10318}"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["{4d36e97b-e325-11ce-bfc1-08002be10318}"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["{4d36e96a-e325-11ce-bfc1-08002be10318}"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["{4d36e968-e325-11ce-bfc1-08002be10318}"] = ("Display", "uninstalling may cause a black screen or drop to basic display until reboot"),
        ["{4d36e96b-e325-11ce-bfc1-08002be10318}"] = ("Input", "uninstalling may disconnect your keyboard until replugged or rebooted"),
        ["{4d36e96f-e325-11ce-bfc1-08002be10318}"] = ("Input", "uninstalling may disconnect your mouse until replugged or rebooted"),
        ["{745a17a0-74d3-11d0-b6fe-00a0c90f57da}"] = ("Input", "uninstalling may disconnect your mouse, keyboard, or USB receiver until replugged or rebooted"),
        ["{d94ee5d8-d189-4994-83d2-f68d7d41b0e6}"] = ("Security", "uninstalling may disrupt TPM / Windows security features"),
        ["{f2e7dd72-6468-4e36-b6f1-6488f42c1b52}"] = ("Firmware", "uninstalling may disrupt system firmware management"),
        ["{50127dc3-0f36-415e-a6cc-4cb3be910b65}"] = ("System", "uninstalling may destabilize Windows or affect boot"),
    };

    private static readonly Dictionary<string, (string Role, string Impact)> CriticalClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System"] = ("System", "uninstalling may destabilize Windows or affect boot"),
        ["DiskDrive"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["SCSIAdapter"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["HDC"] = ("Storage", "uninstalling may cause disk errors or prevent Windows from booting"),
        ["Display"] = ("Display", "uninstalling may cause a black screen or drop to basic display until reboot"),
        ["Keyboard"] = ("Input", "uninstalling may disconnect your keyboard until replugged or rebooted"),
        ["Mouse"] = ("Input", "uninstalling may disconnect your mouse until replugged or rebooted"),
        ["HIDClass"] = ("Input", "uninstalling may disconnect your mouse, keyboard, or USB receiver until replugged or rebooted"),
        ["SecurityDevices"] = ("Security", "uninstalling may disrupt TPM / Windows security features"),
        ["Firmware"] = ("Firmware", "uninstalling may disrupt system firmware management"),
        ["Processor"] = ("System", "uninstalling may destabilize Windows or affect boot"),
    };

    /// <summary>
    /// Pure safety classification for a Driver Store package.
    ///   - 0 Started devices -> Unused (safe to remove; disconnected/ghost devices or pure leftover)
    ///   - Active device on essential hardware (storage, display, input, chipset,
    ///     PCI USB host controller, physical PCI/USB network adapter) -> Critical (protected from batch removal)
    ///   - Active device on a non-core peripheral class -> ActivePeripheral
    /// </summary>
    public static (DriverSafetyTier Tier, string ProtectedRole, string Reason) ClassifySafety(
        string className, string classGuid, IReadOnlyList<BoundDevice> devices)
    {
        var active = devices?.Where(d => d.IsActive).ToList() ?? new List<BoundDevice>();
        if (active.Count == 0)
        {
            int ghosts = devices?.Count ?? 0;
            return (DriverSafetyTier.Unused, "",
                ghosts > 0
                    ? $"Not currently connected ({ghosts} disconnected device(s)) — safe leftover to remove."
                    : "Not used by any device — safe leftover to remove.");
        }

        string cls = (className ?? "").Trim();
        string guid = (classGuid ?? "").Trim();

        if (!string.IsNullOrEmpty(guid) && CriticalClassGuids.TryGetValue(guid, out var byGuid))
        {
            return (DriverSafetyTier.Critical, byGuid.Role,
                $"Currently driving your {byGuid.Role} hardware — {byGuid.Impact}.");
        }
        if (!string.IsNullOrEmpty(cls) && CriticalClassNames.TryGetValue(cls, out var byName))
        {
            return (DriverSafetyTier.Critical, byName.Role,
                $"Currently driving your {byName.Role} hardware — {byName.Impact}.");
        }

        // USB host controllers live under PCI\VEN_...; USB function drivers (e.g. Samsung Mobile USB) live under USB\VID_...
        if (string.Equals(cls, "USB", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guid, "{36fc9e60-c465-11cf-8056-444553540000}", StringComparison.OrdinalIgnoreCase))
        {
            if (active.Any(d => d.InstanceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                                d.InstanceId.StartsWith(@"ACPI\", StringComparison.OrdinalIgnoreCase)))
            {
                return (DriverSafetyTier.Critical, "USB Host",
                    "Currently driving a USB Host controller — uninstalling may disconnect all USB ports.");
            }
        }

        // Physical active network adapters (PCI/USB); virtual adapters (ROOT\, SWD\, etc.) remain ActivePeripheral
        if (string.Equals(cls, "Net", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(guid, "{4d36e972-e325-11ce-bfc1-08002be10318}", StringComparison.OrdinalIgnoreCase))
        {
            if (active.Any(d => d.InstanceId.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) ||
                                d.InstanceId.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)))
            {
                return (DriverSafetyTier.Critical, "Network",
                    "Currently driving a physical Network adapter — uninstalling may drop your network connection.");
            }
        }

        return (DriverSafetyTier.ActivePeripheral, "",
            $"Currently in use by {active.Count} active device(s) — uninstalling will disconnect them.");
    }

    // ── Pure parsers (XML primary, text fallback) ───────────────────────────

    /// <summary>Parses stdout of `pnputil /enum-drivers /devices /format xml`.</summary>
    public static List<DriverPackageItem> ParsePnpUtilXml(string xml)
    {
        var results = new List<DriverPackageItem>();
        if (string.IsNullOrWhiteSpace(xml)) return results;

        int xmlStart = xml.IndexOf('<');
        if (xmlStart < 0) return results;
        string trimmed = xml.Substring(xmlStart).Trim();

        var doc = XDocument.Parse(trimmed);
        var root = doc.Root;
        if (root == null) return results;

        foreach (var d in root.Elements("Driver"))
        {
            string pub = (d.Attribute("DriverName")?.Value ?? "").Trim();
            if (!IsValidOemInfName(pub)) continue;

            string orig = (d.Element("OriginalName")?.Value ?? "").Trim();
            string prov = (d.Element("ProviderName")?.Value ?? "").Trim();
            string cls = (d.Element("ClassName")?.Value ?? "").Trim();
            string guid = (d.Element("ClassGuid")?.Value ?? "").Trim();
            string ver = (d.Element("DriverVersion")?.Value ?? "").Trim();
            string signer = (d.Element("SignerName")?.Value ?? "").Trim();

            var devices = new List<BoundDevice>();
            var devsNode = d.Element("Devices");
            if (devsNode != null)
            {
                foreach (var dev in devsNode.Elements("Device"))
                {
                    string id = (dev.Attribute("InstanceId")?.Value ?? "").Trim();
                    string desc = (dev.Element("DeviceDescription")?.Value ?? "").Trim();
                    string status = (dev.Element("Status")?.Value ?? "").Trim();
                    if (!string.IsNullOrEmpty(id))
                        devices.Add(new BoundDevice(id, desc, status));
                }
            }

            var (tier, role, reason) = ClassifySafety(cls, guid, devices);
            results.Add(new DriverPackageItem
            {
                PublishedName = pub,
                OriginalName = orig,
                ProviderName = prov,
                ClassName = cls,
                ClassGuid = guid,
                DriverVersion = ver,
                SignerName = signer,
                Devices = devices,
                SafetyTier = tier,
                ProtectedRole = role,
                SafetyReason = reason
            });
        }

        return SortPackages(results);
    }

    /// <summary>Fallback parser for plain-text `pnputil /enum-drivers [/devices]` (older Windows 10 builds).</summary>
    public static List<DriverPackageItem> ParsePnpUtilText(string text)
    {
        var results = new List<DriverPackageItem>();
        if (string.IsNullOrWhiteSpace(text)) return results;

        string pub = null, orig = "", prov = "", cls = "", guid = "", ver = "", signer = "";
        var devices = new List<BoundDevice>();
        string curDevId = null, curDevDesc = "", curDevStatus = "";
        bool inDevices = false;

        void FlushDevice()
        {
            if (!string.IsNullOrEmpty(curDevId))
                devices.Add(new BoundDevice(curDevId, curDevDesc, curDevStatus));
            curDevId = null;
            curDevDesc = "";
            curDevStatus = "";
        }

        void FlushPackage()
        {
            FlushDevice();
            if (!string.IsNullOrEmpty(pub) && IsValidOemInfName(pub))
            {
                var copy = new List<BoundDevice>(devices);
                var (tier, role, reason) = ClassifySafety(cls, guid, copy);
                results.Add(new DriverPackageItem
                {
                    PublishedName = pub,
                    OriginalName = orig,
                    ProviderName = prov,
                    ClassName = cls,
                    ClassGuid = guid,
                    DriverVersion = ver,
                    SignerName = signer,
                    Devices = copy,
                    SafetyTier = tier,
                    ProtectedRole = role,
                    SafetyReason = reason
                });
            }
            pub = null; orig = ""; prov = ""; cls = ""; guid = ""; ver = ""; signer = "";
            devices.Clear();
            inDevices = false;
        }

        foreach (var rawLine in text.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                if (inDevices) FlushDevice();
                continue;
            }

            int colon = trimmed.IndexOf(':');
            if (colon < 0) continue;

            string key = trimmed.Substring(0, colon).Trim();
            string val = trimmed.Substring(colon + 1).Trim();

            if (key.Equals("Published Name", StringComparison.OrdinalIgnoreCase))
            {
                FlushPackage();
                pub = val;
            }
            else if (key.Equals("Original Name", StringComparison.OrdinalIgnoreCase)) { inDevices = false; orig = val; }
            else if (key.Equals("Provider Name", StringComparison.OrdinalIgnoreCase)) { inDevices = false; prov = val; }
            else if (key.Equals("Class Name", StringComparison.OrdinalIgnoreCase)) { inDevices = false; cls = val; }
            else if (key.Equals("Class GUID", StringComparison.OrdinalIgnoreCase)) { inDevices = false; guid = val; }
            else if (key.Equals("Driver Version", StringComparison.OrdinalIgnoreCase)) { inDevices = false; ver = val; }
            else if (key.Equals("Signer Name", StringComparison.OrdinalIgnoreCase)) { inDevices = false; signer = val; }
            else if (key.Equals("Devices", StringComparison.OrdinalIgnoreCase)) { inDevices = true; }
            else if (inDevices && key.Equals("Instance ID", StringComparison.OrdinalIgnoreCase))
            {
                FlushDevice();
                curDevId = val;
            }
            else if (inDevices && key.Equals("Device Description", StringComparison.OrdinalIgnoreCase))
            {
                curDevDesc = val;
            }
            else if (inDevices && key.Equals("Status", StringComparison.OrdinalIgnoreCase))
            {
                curDevStatus = val;
            }
        }

        FlushPackage();
        return SortPackages(results);
    }

    private static List<DriverPackageItem> SortPackages(List<DriverPackageItem> items) =>
        items
            .OrderBy(i => i.SafetyTier)
            .ThenBy(i => i.ProviderName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.OriginalName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.PublishedName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // ── Live Driver Store enumeration ───────────────────────────────────────

    public static List<DriverPackageItem> ListDrivers()
    {
        var xmlRun = ProcessRunner.RunWithDetails("pnputil", "/enum-drivers /devices /format xml", Encoding.UTF8);
        if (xmlRun.ExitCode == 0 && xmlRun.Output.IndexOf("<PnpUtil", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            try
            {
                return ParsePnpUtilXml(xmlRun.Output);
            }
            catch (Exception ex)
            {
                AppLogger.LogException("pnputil XML parse failed — falling back to text", ex);
            }
        }

        // Fallback for older Windows 10 builds without /format xml
        var txtRun = ProcessRunner.RunWithDetails("pnputil", "/enum-drivers /devices");
        if (txtRun.ExitCode == 0 && !string.IsNullOrWhiteSpace(txtRun.Output))
            return ParsePnpUtilText(txtRun.Output);

        var basicRun = ProcessRunner.RunWithDetails("pnputil", "/enum-drivers");
        if (basicRun.ExitCode == 0 && !string.IsNullOrWhiteSpace(basicRun.Output))
            return ParsePnpUtilText(basicRun.Output);

        throw new InvalidOperationException(
            $"pnputil failed (exit {xmlRun.ExitCode}): {(string.IsNullOrWhiteSpace(xmlRun.Error) ? xmlRun.Output : xmlRun.Error).Trim()}");
    }

    // ── Backup, Removal & Offline Restore ───────────────────────────────────

    public static (bool Success, string BackupDir, string Error) BackupDriver(DriverPackageItem pkg)
    {
        if (pkg == null || !IsValidOemInfName(pkg.PublishedName))
            return (false, null, $"Invalid OEM INF name: '{pkg?.PublishedName}'.");

        try
        {
            AppPaths.EnsureDataRoot();
            Directory.CreateDirectory(AppPaths.DriverBackupsDir);

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            string stem = Path.GetFileNameWithoutExtension(pkg.PublishedName);
            string origSlug = SanitizeSlug(Path.GetFileNameWithoutExtension(pkg.OriginalName));
            string folderName = string.IsNullOrEmpty(origSlug)
                ? $"{stamp}_{stem}"
                : $"{stamp}_{stem}_{origSlug}";
            string backupDir = Path.Combine(AppPaths.DriverBackupsDir, folderName);
            Directory.CreateDirectory(backupDir);

            var export = ProcessRunner.RunWithDetails("pnputil", $"/export-driver {pkg.PublishedName} \"{backupDir}\"");
            int infCount = Directory.GetFiles(backupDir, "*.inf", SearchOption.AllDirectories).Length;
            if (export.ExitCode != 0 || infCount == 0)
            {
                try { Directory.Delete(backupDir, recursive: true); } catch { }
                string detail = string.IsNullOrWhiteSpace(export.Error) ? export.Output : export.Error;
                return (false, null, $"Backup export failed (exit {export.ExitCode}): {detail.Trim()}");
            }

            var meta = new JsonObject
            {
                ["publishedName"] = pkg.PublishedName,
                ["originalName"] = pkg.OriginalName,
                ["providerName"] = pkg.ProviderName,
                ["className"] = pkg.ClassName,
                ["classGuid"] = pkg.ClassGuid,
                ["driverVersion"] = pkg.DriverVersion,
                ["signerName"] = pkg.SignerName,
                ["backedUpAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["infCount"] = infCount
            };
            File.WriteAllText(
                Path.Combine(backupDir, "metadata.json"),
                meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

            return (true, backupDir, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    /// <summary>
    /// Full safe driver removal:
    ///   1. Validate oem#.inf strictly
    ///   2. Export backup to %ProgramData%\ShieldsUp\driver-backups (abort if backup fails)
    ///   3. Remove any bound/ghost device nodes so Device Manager entries do not linger
    ///   4. Run `pnputil /delete-driver oem#.inf /uninstall /force`
    ///   5. Re-enumerate Driver Store to verify oem#.inf is gone
    /// </summary>
    public static DriverRemovalResult RemoveDriver(DriverPackageItem pkg, bool backupFirst = true)
    {
        if (pkg == null || !IsValidOemInfName(pkg.PublishedName))
            return new DriverRemovalResult(pkg?.PublishedName ?? "", false, null, 0,
                $"Refused: '{pkg?.PublishedName}' is not a third-party oem#.inf package.");

        string backupPath = null;
        if (backupFirst)
        {
            var backup = BackupDriver(pkg);
            if (!backup.Success)
                return new DriverRemovalResult(pkg.PublishedName, false, null, 0,
                    $"Aborted before deletion — {backup.Error}");
            backupPath = backup.BackupDir;
        }

        // Step 1: remove bound/ghost device nodes so disconnected entries don't linger
        int removedNodes = 0;
        foreach (var dev in pkg.Devices)
        {
            if (!IsValidInstanceId(dev.InstanceId)) continue;
            var rm = ProcessRunner.RunWithDetails("pnputil", $"/remove-device \"{dev.InstanceId}\"");
            if (rm.ExitCode == 0) removedNodes++;
        }

        // Step 2: uninstall from any remaining devices + delete from Driver Store
        var del = ProcessRunner.RunWithDetails("pnputil", $"/delete-driver {pkg.PublishedName} /uninstall /force");
        string delOut = (del.Output + "\n" + del.Error).Trim();

        // Step 3: verify package is actually absent from the Driver Store
        bool stillPresent = false;
        try
        {
            stillPresent = ListDrivers().Any(d =>
                string.Equals(d.PublishedName, pkg.PublishedName, StringComparison.OrdinalIgnoreCase));
        }
        catch { /* rely on pnputil exit code if re-enum throws */ }

        if (del.ExitCode == 0 && !stillPresent)
        {
            AppLogger.Log("drivers",
                $"removed {pkg.PublishedName} ({pkg.OriginalName}, {pkg.ProviderName}); nodes={removedNodes}; backup={backupPath ?? "none"}");
            return new DriverRemovalResult(
                pkg.PublishedName, true, backupPath, removedNodes,
                $"Removed {pkg.PublishedName} ({pkg.OriginalName})" +
                (removedNodes > 0 ? $" and {removedNodes} device node(s)" : "") +
                (backupPath != null ? $". Backup saved to {backupPath}." : "."));
        }

        // Exit code 3010 = ERROR_SUCCESS_REBOOT_REQUIRED
        if (del.ExitCode == 3010)
        {
            AppLogger.Log("drivers",
                $"scheduled removal on reboot for {pkg.PublishedName} ({pkg.OriginalName}); backup={backupPath ?? "none"}");
            return new DriverRemovalResult(
                pkg.PublishedName, true, backupPath, removedNodes,
                $"Uninstalled {pkg.PublishedName} — a reboot is required to finish removing the package." +
                (backupPath != null ? $" Backup saved to {backupPath}." : ""));
        }

        AppLogger.Log("drivers", $"failed removing {pkg.PublishedName}: exit={del.ExitCode} {delOut}");
        return new DriverRemovalResult(
            pkg.PublishedName, false, backupPath, removedNodes,
            $"pnputil exited {del.ExitCode}: {FirstLine(delOut)}");
    }

    public static List<DriverBackupEntry> ListBackups()
    {
        var list = new List<DriverBackupEntry>();
        try
        {
            if (!Directory.Exists(AppPaths.DriverBackupsDir)) return list;
            foreach (var dir in Directory.GetDirectories(AppPaths.DriverBackupsDir))
            {
                int infCount = Directory.GetFiles(dir, "*.inf", SearchOption.AllDirectories).Length;
                if (infCount == 0) continue;

                string folderName = Path.GetFileName(dir);
                string pub = folderName, orig = "", prov = "", cls = "", ver = "", when = "";

                string metaPath = Path.Combine(dir, "metadata.json");
                if (File.Exists(metaPath))
                {
                    try
                    {
                        var o = JsonNode.Parse(File.ReadAllText(metaPath)) as JsonObject;
                        pub = o?["publishedName"]?.GetValue<string>() ?? pub;
                        orig = o?["originalName"]?.GetValue<string>() ?? "";
                        prov = o?["providerName"]?.GetValue<string>() ?? "";
                        cls = o?["className"]?.GetValue<string>() ?? "";
                        ver = o?["driverVersion"]?.GetValue<string>() ?? "";
                        when = o?["backedUpAt"]?.GetValue<string>() ?? "";
                    }
                    catch { }
                }

                list.Add(new DriverBackupEntry
                {
                    FolderName = folderName,
                    FolderPath = dir,
                    PublishedName = pub,
                    OriginalName = orig,
                    ProviderName = prov,
                    ClassName = cls,
                    DriverVersion = ver,
                    BackedUpAt = when,
                    InfCount = infCount
                });
            }
        }
        catch { }

        return list.OrderByDescending(b => b.FolderName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static (bool Success, string Message) RestoreBackup(DriverBackupEntry backup)
    {
        if (backup == null || string.IsNullOrWhiteSpace(backup.FolderPath))
            return (false, "No backup selected.");

        // Confinement check: only restore folders strictly inside %ProgramData%\ShieldsUp\driver-backups
        string rootFull = Path.GetFullPath(AppPaths.DriverBackupsDir)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string targetFull = Path.GetFullPath(backup.FolderPath);
        if (!targetFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(targetFull))
            return (false, "Refused: backup path is outside Shields Up's backup directory or missing.");

        var pattern = Path.Combine(targetFull, "*.inf");
        var res = ProcessRunner.RunWithDetails("pnputil", $"/add-driver \"{pattern}\" /subdirs /install");
        string detail = FirstLine((res.Output + "\n" + res.Error).Trim());
        if (res.ExitCode == 0 || res.ExitCode == 3010)
        {
            AppLogger.Log("drivers", $"restored backup {backup.FolderName} (exit={res.ExitCode})");
            return (true, res.ExitCode == 3010
                ? $"Restored {backup.OriginalName} — reboot required to finish applying."
                : $"Restored {backup.OriginalName} into the Driver Store.");
        }
        return (false, $"Restore failed (exit {res.ExitCode}): {detail}");
    }

    // ── Step 3a: Windows Update driver-reinstall toggles (snapshotted) ──────

    private const string WuPolicyKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string ExcludeWuDriversValue = "ExcludeWUDriversInQualityUpdate";

    private const string DriverSearchingKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching";
    private const string SearchOrderConfigValue = "SearchOrderConfig";

    public static DriverWuPolicyStatus GetWuPolicyStatus()
    {
        bool excludeOn = false;
        string excludeEv;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WuPolicyKey);
            int? v = k?.GetValue(ExcludeWuDriversValue) is int i ? i : null;
            excludeOn = v == 1;
            excludeEv = excludeOn
                ? "ExcludeWUDriversInQualityUpdate = 1 — Windows Update will not include drivers ✓"
                : $"ExcludeWUDriversInQualityUpdate = {(v?.ToString() ?? "not set")} — Windows Update may reinstall removed drivers ⚠";
        }
        catch (Exception ex)
        {
            excludeEv = "status unreadable: " + ex.Message;
        }

        bool autoOff = false;
        string autoEv;
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DriverSearchingKey);
            int? v = k?.GetValue(SearchOrderConfigValue) is int i ? i : null;
            autoOff = v == 0;
            autoEv = autoOff
                ? "SearchOrderConfig = 0 — automatic device driver downloads are OFF ✓"
                : $"SearchOrderConfig = {(v?.ToString() ?? "1 (default)")} — Windows automatically downloads vendor drivers on plug-in ⚠";
        }
        catch (Exception ex)
        {
            autoEv = "status unreadable: " + ex.Message;
        }

        return new DriverWuPolicyStatus(excludeOn, excludeEv, autoOff, autoEv);
    }

    public static List<string> SetExcludeWuDrivers(bool exclude)
    {
        var failures = new List<string>();
        try
        {
            if (exclude)
            {
                string prev = "absent";
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(WuPolicyKey))
                {
                    if (k?.GetValue(ExcludeWuDriversValue) is int i) prev = i.ToString();
                }
                SaveWuSnapshot(s => s["excludeWuDrivers"] = JsonValue.Create(prev));

                using var w = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(WuPolicyKey);
                w.SetValue(ExcludeWuDriversValue, 1, Microsoft.Win32.RegistryValueKind.DWord);
                AppLogger.Log("drivers", "enabled ExcludeWUDriversInQualityUpdate=1");
            }
            else
            {
                var snap = LoadWuSnapshot();
                string prev = snap?["excludeWuDrivers"]?.GetValue<string>();
                using var w = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(WuPolicyKey);
                if (prev == null || prev == "absent")
                    w.DeleteValue(ExcludeWuDriversValue, throwOnMissingValue: false);
                else if (int.TryParse(prev, out int n))
                    w.SetValue(ExcludeWuDriversValue, n, Microsoft.Win32.RegistryValueKind.DWord);
                ClearWuSnapshot(s => s.Remove("excludeWuDrivers"));
                AppLogger.Log("drivers", $"restored ExcludeWUDriversInQualityUpdate ({prev ?? "absent"})");
            }
        }
        catch (Exception ex) { failures.Add(ex.Message); }
        return failures;
    }

    public static List<string> SetAutoDeviceInstallOff(bool disable)
    {
        var failures = new List<string>();
        try
        {
            if (disable)
            {
                string prev = "absent";
                using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(DriverSearchingKey))
                {
                    if (k?.GetValue(SearchOrderConfigValue) is int i) prev = i.ToString();
                }
                SaveWuSnapshot(s => s["searchOrderConfig"] = JsonValue.Create(prev));

                using var w = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(DriverSearchingKey);
                w.SetValue(SearchOrderConfigValue, 0, Microsoft.Win32.RegistryValueKind.DWord);
                AppLogger.Log("drivers", "set DriverSearching\\SearchOrderConfig=0");
            }
            else
            {
                var snap = LoadWuSnapshot();
                string prev = snap?["searchOrderConfig"]?.GetValue<string>();
                using var w = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(DriverSearchingKey);
                if (prev == null || prev == "absent")
                    w.SetValue(SearchOrderConfigValue, 1, Microsoft.Win32.RegistryValueKind.DWord);
                else if (int.TryParse(prev, out int n))
                    w.SetValue(SearchOrderConfigValue, n, Microsoft.Win32.RegistryValueKind.DWord);
                ClearWuSnapshot(s => s.Remove("searchOrderConfig"));
                AppLogger.Log("drivers", $"restored DriverSearching\\SearchOrderConfig ({prev ?? "1"})");
            }
        }
        catch (Exception ex) { failures.Add(ex.Message); }
        return failures;
    }

    // ── Step 3b: Built-in wushowhide via Windows Update Agent COM ───────────

    /// <summary>
    /// Queries Windows Update Agent (Microsoft.Update.Session) for non-installed
    /// driver updates (both offered and hidden) — the exact COM API used by
    /// Microsoft's wushowhide.diagcab.
    /// </summary>
    public static (List<WuDriverUpdateItem> Items, string Error) ScanPendingWuDrivers()
    {
        var items = new List<WuDriverUpdateItem>();
        object session = null;
        object searcher = null;
        object result = null;
        object updates = null;
        try
        {
            var t = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (t == null)
                return (items, "Windows Update Agent COM interface (Microsoft.Update.Session) is not available on this system.");

            session = Activator.CreateInstance(t);
            dynamic dynSession = session;
            searcher = dynSession.CreateUpdateSearcher();
            dynamic dynSearcher = searcher;
            result = dynSearcher.Search("IsInstalled=0 and Type='Driver'");
            dynamic dynResult = result;
            updates = dynResult.Updates;
            dynamic dynUpdates = updates;

            int count = (int)dynUpdates.Count;
            for (int i = 0; i < count; i++)
            {
                object u = null;
                object ident = null;
                try
                {
                    u = dynUpdates.Item(i);
                    dynamic du = u;
                    ident = du.Identity;
                    dynamic di = ident;
                    string id = (string)di.UpdateID ?? "";
                    string title = (string)du.Title ?? "";
                    string desc = (string)du.Description ?? "";
                    bool hidden = (bool)du.IsHidden;
                    items.Add(new WuDriverUpdateItem
                    {
                        UpdateId = id,
                        Title = title,
                        Description = desc,
                        IsHidden = hidden
                    });
                }
                finally
                {
                    ReleaseCom(ident);
                    ReleaseCom(u);
                }
            }

            return (items.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase).ToList(), null);
        }
        catch (Exception ex)
        {
            return (items, $"Windows Update scan failed (service may be disabled or offline): {ex.Message}");
        }
        finally
        {
            ReleaseCom(updates);
            ReleaseCom(result);
            ReleaseCom(searcher);
            ReleaseCom(session);
        }
    }

    public static (bool Success, string Error) SetWuDriverHidden(string updateId, bool hide)
    {
        if (string.IsNullOrWhiteSpace(updateId))
            return (false, "Missing update ID.");

        object session = null;
        object searcher = null;
        object result = null;
        object updates = null;
        try
        {
            var t = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (t == null)
                return (false, "Microsoft.Update.Session is not available.");

            session = Activator.CreateInstance(t);
            dynamic dynSession = session;
            searcher = dynSession.CreateUpdateSearcher();
            dynamic dynSearcher = searcher;
            result = dynSearcher.Search("IsInstalled=0 and Type='Driver'");
            dynamic dynResult = result;
            updates = dynResult.Updates;
            dynamic dynUpdates = updates;

            int count = (int)dynUpdates.Count;
            for (int i = 0; i < count; i++)
            {
                object u = null;
                object ident = null;
                try
                {
                    u = dynUpdates.Item(i);
                    dynamic du = u;
                    ident = du.Identity;
                    dynamic di = ident;
                    string id = (string)di.UpdateID ?? "";
                    if (string.Equals(id, updateId, StringComparison.OrdinalIgnoreCase))
                    {
                        du.IsHidden = hide;
                        AppLogger.Log("drivers", $"{(hide ? "hid" : "unhid")} WU driver update {id} ({du.Title})");
                        return (true, null);
                    }
                }
                finally
                {
                    ReleaseCom(ident);
                    ReleaseCom(u);
                }
            }
            return (false, "Driver update is no longer in the Windows Update catalog.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            ReleaseCom(updates);
            ReleaseCom(result);
            ReleaseCom(searcher);
            ReleaseCom(session);
        }
    }

    // ── Snapshot & helpers ──────────────────────────────────────────────────

    private static JsonObject LoadWuSnapshot()
    {
        try
        {
            if (!File.Exists(AppPaths.DriverWuStatePath)) return null;
            return JsonNode.Parse(File.ReadAllText(AppPaths.DriverWuStatePath)) as JsonObject;
        }
        catch { return null; }
    }

    private static void SaveWuSnapshot(Action<JsonObject> mutate)
    {
        AppPaths.EnsureDataRoot();
        var root = LoadWuSnapshot() ?? new JsonObject();
        mutate(root);
        File.WriteAllText(AppPaths.DriverWuStatePath,
            root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void ClearWuSnapshot(Action<JsonObject> mutate)
    {
        var root = LoadWuSnapshot();
        if (root == null) return;
        mutate(root);
        if (root.Count == 0)
        {
            try { File.Delete(AppPaths.DriverWuStatePath); } catch { }
        }
        else
        {
            File.WriteAllText(AppPaths.DriverWuStatePath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    private static string SanitizeSlug(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var sb = new StringBuilder(input.Length);
        foreach (char c in input)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
        }
        return sb.Length > 32 ? sb.ToString(0, 32) : sb.ToString();
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(no output)";
        foreach (var line in text.Split('\n'))
        {
            var t = line.Trim();
            if (!string.IsNullOrEmpty(t)) return t;
        }
        return "(no output)";
    }

    private static void ReleaseCom(object obj)
    {
        if (obj != null && Marshal.IsComObject(obj))
        {
            try { Marshal.FinalReleaseComObject(obj); } catch { }
        }
    }
}
