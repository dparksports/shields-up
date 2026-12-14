// Shields Up self-test suite:
//   Part A (live loopback MCP bridge):
//     1. session.json appears in scratch root with this pid and mutatingAllowed=false
//     2. initialize handshake answers as shieldsup
//     3. tools/list exposes the 5 read-only tools (firewall summary/rules + shieldsup_status + startup_status + third_party_drivers)
//     4. tools/call exercises all 5 read-only tools over HTTP/1.1 JSON-RPC
//     5. mutating tool names are rejected as unknown
//     6. Stop removes session.json
//   Part B (security, reliability & hardening unit invariants):
//     7. AttackSurfaceService.ParseKernelDebugOn (regression guard against recoveryenabled Yes + debug No)
//     8. ScheduledTaskGuard.Classify (PT72H / battery kill defaults vs PT0S healthy)
//     9. NameResolutionDoors pure state transitions (LLMNR, NetBIOS, mDNS)
//    10. StartupSurfaceService.ClassifyTask & KindOfLocation
//    11. ServiceHelper.ResolveRestoreStartType (Auto vs Manual/null) & ProcessRunner.ResolveTool System32 pinning
//    12. TelemetryRulesService (11 rules incl. 3 Search/Bing feature toggles + registry/JSON write allow-list guards)
//    13. DriverCleanupService (oem#.inf validation, XML/text pnputil parsers, critical vs safe driver classification)
using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ShieldsUp.Core.Agent;
using ShieldsUp.Core.Helpers;
using ShieldsUp.Core.Services;

int failures = 0;
void Check(string name, bool pass, string evidence = "")
{
    Console.WriteLine($"{(pass ? "PASS" : "FAIL")}  {name}{(pass || evidence.Length == 0 ? "" : "  — " + evidence)}");
    if (!pass) failures++;
}

// ── Part A: Live loopback read-only MCP bridge ─────────────────────────────
// Use an isolated scratch root under GetTempPath() (redirected into .citmp by
// local-ci.ps1) so the self-test runs non-elevated even after Shields Up has
// hardened %ProgramData%\ShieldsUp (Admins/SYSTEM write, Users read-only) and
// never collides with a live session.json.
string testRoot = Path.Combine(Path.GetTempPath(), "shieldsup-selftest-" + Guid.NewGuid().ToString("N"));
string sessionPath = Path.Combine(testRoot, "agent", "session.json");
ShieldsUpAgentBridge.Wire(testRoot);
var (ok, message) = ShieldsUpAgentBridge.Start();
Check("1a session starts", ok, message);

var session = JsonNode.Parse(File.Exists(sessionPath) ? File.ReadAllText(sessionPath) : "{}") as JsonObject;
Check("1b session.json carries this pid, port 4786x, mutating off",
    session?["pid"]?.GetValue<int>() == Environment.ProcessId &&
    session["port"]?.GetValue<int>() >= 47861 && session["port"]?.GetValue<int>() < 47881 &&
    session["mutatingAllowed"]?.GetValue<bool>() == false,
    File.Exists(sessionPath) ? "port=" + session?["port"] : "file missing");
int port = session?["port"]?.GetValue<int>() ?? 47861;
string token = session?["token"]?.GetValue<string>() ?? "";

string Post(string json, string auth = null)
{
    using var c = new TcpClient("127.0.0.1", port);
    using var s = c.GetStream();
    string req = "POST / HTTP/1.1\r\n" +
                 $"Host: 127.0.0.1:{port}\r\n" +
                 $"Authorization: {auth ?? $"Bearer {token}"}\r\n" +
                 $"Content-Length: {Encoding.UTF8.GetBytes(json).Length}\r\n" +
                 "Connection: close\r\n\r\n" + json;
    byte[] bytes = Encoding.UTF8.GetBytes(req);
    s.Write(bytes, 0, bytes.Length);
    s.Flush();
    var buf = new byte[65536];
    using var ms = new MemoryStream();
    int n;
    try { while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); } catch { }
    string raw = Encoding.UTF8.GetString(ms.ToArray());
    int split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
    return split >= 0 ? raw.Substring(split + 4) : "";
}

var init = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\"," +
    "\"params\":{\"protocolVersion\":\"2025-06-18\",\"clientInfo\":{\"name\":\"su-selftest\"}}}")) as JsonObject;
Check("2a handshake answers as shieldsup",
    init?["result"]?["serverInfo"]?["name"]?.GetValue<string>() == "shieldsup");

var list = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}")) as JsonObject;
var names = (list?["result"]?["tools"] as JsonArray)?.Select(t => t["name"].GetValue<string>()).OrderBy(x => x).ToList();
var expectedTools = new[] { "get_firewall_summary", "get_shieldsup_status", "get_startup_status", "list_firewall_rules", "list_third_party_drivers" };
Check("3a tools/list exposes the 5 read-only tools",
    names != null && names.SequenceEqual(expectedTools),
    names != null ? string.Join(",", names) : "no tools");

var call = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"get_firewall_summary\",\"arguments\":{}}}")) as JsonObject;
var structured = call?["result"]?["structuredContent"];
int total = (structured?["inbound_total"]?.GetValue<int>() ?? -1) + (structured?["outbound_total"]?.GetValue<int>() ?? -1);
Check("4a get_firewall_summary returns real counts via COM",
    call?["result"]?["isError"]?.GetValue<bool>() == false && total > 0,
    "in+out=" + total);

var rules = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"list_firewall_rules\",\"arguments\":{\"direction\":\"out\",\"max\":5}}}")) as JsonObject;
var rows = rules?["result"]?["structuredContent"]?["rows"] as JsonArray;
Check("4b list_firewall_rules returns rows",
    rows != null && rows.Count > 0 && rows.Count <= 5, "rows=" + (rows?.Count ?? 0));

var posture = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"get_shieldsup_status\",\"arguments\":{}}}")) as JsonObject;
var doors = posture?["result"]?["structuredContent"]?["doors"] as JsonObject;
Check("4c get_shieldsup_status returns all 9 doors + hardening block",
    posture?["result"]?["isError"]?.GetValue<bool>() == false &&
    doors != null && doors.Count == 9 &&
    doors["llmnr"] != null && doors["netbios"] != null && doors["mdns"] != null && doors["hotpatch_monitoring"] != null,
    doors != null ? $"doors={doors.Count}" : "missing doors");

var startup = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"get_startup_status\",\"arguments\":{}}}")) as JsonObject;
var startupBody = startup?["result"]?["structuredContent"] as JsonObject;
Check("4d get_startup_status returns logon + classified task counts",
    startup?["result"]?["isError"]?.GetValue<bool>() == false &&
    (startupBody?["windows_inbox_task_count"]?.GetValue<int>() ?? -1) >= 0 &&
    (startupBody?["third_party_task_count"]?.GetValue<int>() ?? -1) >= 0,
    $"inbox={startupBody?["windows_inbox_task_count"]}, thirdParty={startupBody?["third_party_task_count"]}");

var drvCall = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":61,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"list_third_party_drivers\",\"arguments\":{}}}")) as JsonObject;
var drvBody = drvCall?["result"]?["structuredContent"] as JsonObject;
Check("4e list_third_party_drivers returns Driver Store inventory + WU policy flags",
    drvCall?["result"]?["isError"]?.GetValue<bool>() == false &&
    drvBody?["drivers"] is JsonArray &&
    drvBody?["wu_exclude_drivers"] != null &&
    drvBody?["auto_device_install_off"] != null,
    $"count={drvBody?["count"]}");

var noMut = JsonNode.Parse(Post("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\"," +
    "\"params\":{\"name\":\"apply_profile\",\"arguments\":{}}}")) as JsonObject;
string noMutText = ((noMut?["result"]?["content"] as JsonArray)?[0]?["text"]?.GetValue<string>() ?? "");
Check("5a mutating-looking tool is unknown on this surface",
    noMut?["result"]?["isError"]?.GetValue<bool>() == true && noMutText.Contains("Unknown tool"),
    noMutText.Length > 60 ? noMutText.Substring(0, 60) : noMutText);

ShieldsUpAgentBridge.Stop();
Check("6a Stop removes the session file", !File.Exists(sessionPath));
try { if (Directory.Exists(testRoot)) Directory.Delete(testRoot, recursive: true); } catch { }

// ── Part B: Security, reliability & hardening unit checks ──────────────────

string normalBcd = """
Windows Boot Loader
-------------------
identifier              {current}
recoveryenabled         Yes
debug                   No
hypervisordebug         Off
""";
string enabledBcd = """
Windows Boot Loader
-------------------
identifier              {current}
recoveryenabled         No
debug                   Yes
""";
Check("7a ParseKernelDebugOn rejects 'recoveryenabled Yes + debug No' false positive",
    !AttackSurfaceService.ParseKernelDebugOn(normalBcd) &&
    AttackSurfaceService.ParseKernelDebugOn(enabledBcd));

var h72 = ScheduledTaskGuard.Classify(true, "PT72H", true, true);
var hBatt = ScheduledTaskGuard.Classify(true, "PT0S", false, true);
var hGood = ScheduledTaskGuard.Classify(true, "PT0S", false, false);
Check("8a ScheduledTaskGuard flags PT72H and battery kill defaults, approves PT0S",
    !h72.Healthy && !hBatt.Healthy && hGood.Healthy);

Check("9a NameResolutionDoors pure state transitions",
    NameResolutionDoors.LlmnrOpenFromValue(null) &&
    NameResolutionDoors.LlmnrOpenFromValue(1) &&
    !NameResolutionDoors.LlmnrOpenFromValue(0) &&
    NameResolutionDoors.ComputeNetbiosState(3, 0) == NameResolutionDoors.NbState.None &&
    NameResolutionDoors.ComputeNetbiosState(3, 2) == NameResolutionDoors.NbState.Partial &&
    NameResolutionDoors.ComputeNetbiosState(3, 3) == NameResolutionDoors.NbState.Closed &&
    !NameResolutionDoors.MdnsClosedFromRuleCount(0) &&
    NameResolutionDoors.MdnsClosedFromRuleCount(1));

Check("10a StartupSurfaceService classifies inbox vs third-party tasks & logon locations",
    StartupSurfaceService.ClassifyTask(@"\Microsoft\Windows\Defrag\ScheduledDefrag") == StartupSurfaceService.TaskGroup.Inbox &&
    StartupSurfaceService.ClassifyTask(@"\Microsoft\EdgeUpdate\MicrosoftEdgeUpdateTaskMachineCore") == StartupSurfaceService.TaskGroup.ThirdParty &&
    StartupSurfaceService.ClassifyTask(@"\ShieldsUpStartupTask") == StartupSurfaceService.TaskGroup.ThirdParty &&
    StartupSurfaceService.KindOfLocation("HKCU Run") == StartupSurfaceService.LogonKind.Registry &&
    StartupSurfaceService.KindOfLocation("User Startup") == StartupSurfaceService.LogonKind.Folder);

Check("11a ServiceHelper restores Auto vs Manual/null accurately",
    ServiceHelper.ResolveRestoreStartType("Auto") == ServiceHelper.SERVICE_AUTO_START &&
    ServiceHelper.ResolveRestoreStartType("Manual") == ServiceHelper.SERVICE_DEMAND_START &&
    ServiceHelper.ResolveRestoreStartType(null) == ServiceHelper.SERVICE_DEMAND_START);

string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
Check("11b ProcessRunner.ResolveTool pins unqualified system binaries to System32",
    ProcessRunner.ResolveTool("netsh").StartsWith(sys32, StringComparison.OrdinalIgnoreCase) &&
    ProcessRunner.ResolveTool("bcdedit").StartsWith(sys32, StringComparison.OrdinalIgnoreCase) &&
    ProcessRunner.ResolveTool("powershell").StartsWith(sys32, StringComparison.OrdinalIgnoreCase));

Check("11c AppManagerService includes MicrosoftStickyNotes & rejects non-existent OneDrive binary",
    AppManagerService.BloatwarePatterns.Contains("MicrosoftStickyNotes") &&
    !AppManagerService.IsTrustedOneDriveBinary(@"C:\nonexistent\OneDriveSetup.exe", "OneDriveSetup.exe"));

var telemetrySvc = new TelemetryRulesService();
var allRules = telemetrySvc.Rules;
var regRules = allRules.Where(r => r.OptOut?.Type == "registry").ToList();
Check("12a TelemetryRulesService loads all 11 rules including 3 Search/Bing feature toggles",
    allRules.Count == 11 && allRules.Count(r => r.IsFeatureToggle) == 3,
    $"count={allRules.Count}, feature={allRules.Count(r => r.IsFeatureToggle)}");

Check("12b TelemetryRulesService registry & JSON write allow-lists enforce confinement",
    regRules.All(r => TelemetryRulesService.IsRegistryWriteAllowed(r.OptOut.RegKey)) &&
    !TelemetryRulesService.IsRegistryWriteAllowed(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters") &&
    !TelemetryRulesService.IsRegistryWriteAllowed(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run") &&
    TelemetryRulesService.IsJsonPathAllowed(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "User", "settings.json")) &&
    !TelemetryRulesService.IsJsonPathAllowed(Path.Combine(sys32, "drivers", "etc", "hosts")));

Check("13a DriverCleanupService oem#.inf and InstanceId validation rejects inbox/injection inputs",
    DriverCleanupService.IsValidOemInfName("oem5.inf") &&
    DriverCleanupService.IsValidOemInfName("OEM123.INF") &&
    !DriverCleanupService.IsValidOemInfName("usb.inf") &&
    !DriverCleanupService.IsValidOemInfName(@"..\oem5.inf") &&
    !DriverCleanupService.IsValidOemInfName("oem5.inf /force & calc") &&
    DriverCleanupService.IsValidInstanceId(@"USB\VID_04E8&PID_6860\R5CT123456") &&
    !DriverCleanupService.IsValidInstanceId("USB\\VID_04E8\" /force"));

string samplePnpXml = """
<?xml version="1.0" encoding="utf-8"?>
<PnpUtil Version="10.0.26300" Command="/enum-drivers /devices /format xml">
  <Driver DriverName="oem5.inf">
    <OriginalName>ssudbus.inf</OriginalName>
    <ProviderName>SAMSUNG Electronics Co., Ltd. </ProviderName>
    <ClassName>USB</ClassName>
    <ClassGuid>{36fc9e60-c465-11cf-8056-444553540000}</ClassGuid>
    <DriverVersion>04/08/2026 2.21.4.0</DriverVersion>
    <SignerName>Microsoft Windows Hardware Compatibility Publisher</SignerName>
    <Devices>
      <Device InstanceId="USB\VID_04E8&amp;PID_6860\ABC123">
        <DeviceDescription>SAMSUNG Mobile USB Composite Device</DeviceDescription>
        <Status>Disconnected</Status>
      </Device>
    </Devices>
  </Driver>
  <Driver DriverName="oem12.inf">
    <OriginalName>nv_dispi.inf</OriginalName>
    <ProviderName>NVIDIA</ProviderName>
    <ClassName>Display</ClassName>
    <ClassGuid>{4d36e968-e325-11ce-bfc1-08002be10318}</ClassGuid>
    <DriverVersion>07/22/2026 32.0.15.6000</DriverVersion>
    <SignerName>Microsoft Windows Hardware Compatibility Publisher</SignerName>
    <Devices>
      <Device InstanceId="PCI\VEN_10DE&amp;DEV_2684\4&amp;1234">
        <DeviceDescription>NVIDIA GeForce RTX</DeviceDescription>
        <Status>Started</Status>
      </Device>
    </Devices>
  </Driver>
</PnpUtil>
""";
var parsedXml = DriverCleanupService.ParsePnpUtilXml(samplePnpXml);
var samsungXml = parsedXml.FirstOrDefault(d => d.PublishedName == "oem5.inf");
var nvidiaXml = parsedXml.FirstOrDefault(d => d.PublishedName == "oem12.inf");
Check("13b DriverCleanupService.ParsePnpUtilXml parses packages, trims provider, labels usage clearly",
    parsedXml.Count == 2 &&
    samsungXml != null &&
    samsungXml.ProviderName == "SAMSUNG Electronics Co., Ltd." &&
    samsungXml.ActiveCount == 0 && samsungXml.GhostCount == 1 &&
    samsungXml.SafetyTier == DriverCleanupService.DriverSafetyTier.Unused &&
    samsungXml.SafetyLabel == "Disconnected (1)" &&
    nvidiaXml != null &&
    nvidiaXml.ActiveCount == 1 &&
    nvidiaXml.SafetyTier == DriverCleanupService.DriverSafetyTier.Critical &&
    nvidiaXml.ProtectedRole == "Display" &&
    nvidiaXml.SafetyLabel == "In use · Display");

string samplePnpText = """
Microsoft PnP Utility

Published Name:     oem5.inf
Original Name:      ssudbus.inf
Provider Name:      SAMSUNG Electronics Co., Ltd.
Class Name:         USB
Class GUID:         {36fc9e60-c465-11cf-8056-444553540000}
Driver Version:     04/08/2026 2.21.4.0
Signer Name:        Microsoft Windows Hardware Compatibility Publisher
Devices:
    Instance ID:        USB\VID_04E8&PID_6860\ABC123
    Device Description: SAMSUNG Mobile USB Composite Device
    Status:             Disconnected
""";
var parsedTxt = DriverCleanupService.ParsePnpUtilText(samplePnpText);
Check("13c DriverCleanupService.ParsePnpUtilText fallback parses plain-text pnputil output",
    parsedTxt.Count == 1 &&
    parsedTxt[0].PublishedName == "oem5.inf" &&
    parsedTxt[0].OriginalName == "ssudbus.inf" &&
    parsedTxt[0].GhostCount == 1 &&
    parsedTxt[0].SafetyTier == DriverCleanupService.DriverSafetyTier.Unused);

var activePhone = DriverCleanupService.ClassifySafety(
    "USB", "{36fc9e60-c465-11cf-8056-444553540000}",
    new[] { new DriverCleanupService.BoundDevice(@"USB\VID_04E8&PID_6860\123", "SAMSUNG Mobile USB", "Started") });
var activeUsbHost = DriverCleanupService.ClassifySafety(
    "USB", "{36fc9e60-c465-11cf-8056-444553540000}",
    new[] { new DriverCleanupService.BoundDevice(@"PCI\VEN_8086&DEV_7AE0\3&1158", "Intel USB 3.20 eXtensible Host Controller", "Started") });
var unusedNet = DriverCleanupService.ClassifySafety(
    "Net", "{4d36e972-e325-11ce-bfc1-08002be10318}",
    Array.Empty<DriverCleanupService.BoundDevice>());
var activePhysicalNic = DriverCleanupService.ClassifySafety(
    "Net", "{4d36e972-e325-11ce-bfc1-08002be10318}",
    new[] { new DriverCleanupService.BoundDevice(@"PCI\VEN_8086&DEV_15F3\4&123", "Intel Ethernet Controller", "Started") });
var activeInput = DriverCleanupService.ClassifySafety(
    "HIDClass", "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}",
    new[] { new DriverCleanupService.BoundDevice(@"USB\VID_046D&PID_C52B\123", "Logitech USB Input Device", "Started") });
Check("13d DriverCleanupService.ClassifySafety distinguishes peripheral USB from PCI USB host controllers, active input, and unused vs active NICs",
    activePhone.Tier == DriverCleanupService.DriverSafetyTier.ActivePeripheral &&
    activeUsbHost.Tier == DriverCleanupService.DriverSafetyTier.Critical && activeUsbHost.ProtectedRole == "USB Host" &&
    activeInput.Tier == DriverCleanupService.DriverSafetyTier.Critical && activeInput.ProtectedRole == "Input" &&
    unusedNet.Tier == DriverCleanupService.DriverSafetyTier.Unused &&
    activePhysicalNic.Tier == DriverCleanupService.DriverSafetyTier.Critical && activePhysicalNic.ProtectedRole == "Network");

Console.WriteLine(failures == 0 ? "SHIELDS UP SELF-TEST PASSED" : $"SELF-TEST FAILED ({failures} check(s))");
return failures == 0 ? 0 : 1;
