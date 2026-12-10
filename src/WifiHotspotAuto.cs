using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Foundation;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;

namespace WifiHotspotAuto
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool autostart = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase))
                    autostart = true;
                if (string.Equals(a, "--test", StringComparison.OrdinalIgnoreCase))
                {
                    RunTest();
                    return;
                }
            }

            bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent())
                .IsInRole(WindowsBuiltInRole.Administrator);
            if (!elevated)
            {
                MessageBox.Show("本程序需要管理员权限。请右键 WifiHotspotAuto.exe，选择“以管理员身份运行”。",
                    "Wi-Fi 热点自启", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, "WifiHotspotAuto_SingleInstance", out created))
            {
                if (!created)
                {
                    if (!autostart)
                    {
                        MessageBox.Show("程序已在运行，请从系统托盘打开设置。",
                            "Wi-Fi 热点自启", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    WriteErrorLog("UI", e.Exception);
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    WriteErrorLog("APP", e.ExceptionObject);
                };
                Application.Run(new TrayApp(autostart));
            }
        }

        private static void WriteErrorLog(string tag, object ex)
        {
            string entry = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + tag + ": " + ex + "\r\n";
            try
            {
                File.AppendAllText(Path.Combine(Config.AppDir, "error.txt"), entry, new UTF8Encoding(false));
            }
            catch
            {
                try
                {
                    File.AppendAllText(Path.Combine(Application.StartupPath, "error.txt"), entry, new UTF8Encoding(false));
                }
                catch { }
            }
        }

        private static void RunTest()
        {
            string path = Path.Combine(Application.StartupPath, "winrt_test_result.txt");
            try
            {
                var profile = NetworkInformation.GetInternetConnectionProfile();
                var sb = new StringBuilder();
                sb.AppendLine("profile=" + (profile == null ? "null" : profile.ProfileName));
                if (profile != null)
                {
                    var mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                    sb.AppendLine("state=" + mgr.TetheringOperationalState);
                    var ap = mgr.GetCurrentAccessPointConfiguration();
                    sb.AppendLine("ssid=" + ap.Ssid);
                    sb.AppendLine("band=" + ap.Band);
                }
                sb.AppendLine("--- network priority ---");
                sb.AppendLine(NetworkPriority.DescribeAdapters());
                File.WriteAllText(path, sb.ToString());
            }
            catch (Exception ex)
            {
                try { File.WriteAllText(path, "ERR: " + ex); } catch { }
            }
        }
    }

    internal static class AppIcon
    {
        public static Icon Load()
        {
            try
            {
                Icon icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (icon != null) return icon;
            }
            catch { }
            return (Icon)SystemIcons.Application.Clone();
        }
    }

    internal static class ProcessUtil
    {
        public static Encoding GetConsoleEncoding()
        {
            try
            {
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch
            {
                return Encoding.Default;
            }
        }

        internal static string DecodeAuto(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            try
            {
                return new UTF8Encoding(false, true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                return GetConsoleEncoding().GetString(bytes);
            }
        }

        private static byte[] ReadAllBytesSafe(Stream stream)
        {
            try
            {
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[4096];
                    int n;
                    while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                        ms.Write(buf, 0, n);
                    return ms.ToArray();
                }
            }
            catch
            {
                return new byte[0];
            }
        }

        public static string Run(string fileName, string args, int timeoutMs, out int exitCode, out bool timedOut)
        {
            timedOut = false;
            var psi = new ProcessStartInfo();
            psi.FileName = fileName;
            psi.Arguments = args;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            try
            {
                using (var p = new Process())
                {
                    p.StartInfo = psi;
                    p.Start();

                    byte[] outBytes = new byte[0];
                    byte[] errBytes = new byte[0];

                    var tOut = new Thread(delegate() { outBytes = ReadAllBytesSafe(p.StandardOutput.BaseStream); });
                    var tErr = new Thread(delegate() { errBytes = ReadAllBytesSafe(p.StandardError.BaseStream); });
                    tOut.IsBackground = true;
                    tErr.IsBackground = true;
                    tOut.Start();
                    tErr.Start();

                    if (!p.WaitForExit(timeoutMs))
                    {
                        timedOut = true;
                        try { p.Kill(); } catch { }
                        tOut.Join(500);
                        tErr.Join(500);
                        exitCode = -1;
                        return DecodeAuto(outBytes) + DecodeAuto(errBytes);
                    }

                    tOut.Join(1000);
                    tErr.Join(1000);
                    exitCode = p.ExitCode;
                    return DecodeAuto(outBytes) + DecodeAuto(errBytes);
                }
            }
            catch (Exception ex)
            {
                exitCode = -1;
                return ex.Message;
            }
        }
    }

    internal sealed class Config
    {
        private const string DpapiPrefix = "dpapi:";
        private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("WifiHotspotAuto.Config.v1");

        public string WifiSsid = "";
        public string WifiPassword = "";
        public string HotspotSsid = "DESKTOP_HOTSPOT";
        public string HotspotPassword = "12345678";
        public int Band = 1; // 0 = 2.4G, 1 = 5G, 2 = auto
        public int NetworkPriorityMode = 1; // 0 = system auto, 1 = ethernet first, 2 = wifi first, 3 = custom
        public int EthernetMetric = 10;
        public int WifiMetric = 500;
        public bool AutoStart = false;
        public bool StartMinimized = true;

        public Config Clone()
        {
            var c = new Config();
            c.WifiSsid = WifiSsid;
            c.WifiPassword = WifiPassword;
            c.HotspotSsid = HotspotSsid;
            c.HotspotPassword = HotspotPassword;
            c.Band = Band;
            c.NetworkPriorityMode = NetworkPriorityMode;
            c.EthernetMetric = EthernetMetric;
            c.WifiMetric = WifiMetric;
            c.AutoStart = AutoStart;
            c.StartMinimized = StartMinimized;
            return c;
        }

        public static string AppDir
        {
            get
            {
                string d = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "WifiHotspotAuto");
                Directory.CreateDirectory(d);
                return d;
            }
        }

        public static string ConfigPath { get { return Path.Combine(AppDir, "config.ini"); } }
        public static string LogPath { get { return Path.Combine(AppDir, "log.txt"); } }

        public static Config Load()
        {
            var c = new Config();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    foreach (string raw in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                    {
                        string line = raw;
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        string k = line.Substring(0, i).Trim();
                        string v = line.Substring(i + 1);
                        switch (k)
                        {
                            case "WifiSsid": c.WifiSsid = v; break;
                            case "WifiPassword": c.WifiPassword = UnprotectSecret(v); break;
                            case "HotspotSsid": c.HotspotSsid = v; break;
                            case "HotspotPassword": c.HotspotPassword = UnprotectSecret(v); break;
                            case "Band":
                                int b;
                                if (int.TryParse(v, out b) && b >= 0 && b <= 2) c.Band = b;
                                break;
                            case "NetworkPriorityMode":
                                int pm;
                                if (int.TryParse(v, out pm) && pm >= 0 && pm <= 3) c.NetworkPriorityMode = pm;
                                break;
                            case "EthernetMetric":
                                int em;
                                if (int.TryParse(v, out em) && em >= 1 && em <= 9999) c.EthernetMetric = em;
                                break;
                            case "WifiMetric":
                                int wm;
                                if (int.TryParse(v, out wm) && wm >= 1 && wm <= 9999) c.WifiMetric = wm;
                                break;
                            case "AutoStart": c.AutoStart = v == "1"; break;
                            case "StartMinimized": c.StartMinimized = v == "1"; break;
                        }
                    }
                }
            }
            catch { }
            return c;
        }

        public void Save()
        {
            var sb = new StringBuilder();
            sb.AppendLine("WifiSsid=" + OneLine(WifiSsid));
            sb.AppendLine("WifiPassword=" + OneLine(ProtectSecret(WifiPassword)));
            sb.AppendLine("HotspotSsid=" + OneLine(HotspotSsid));
            sb.AppendLine("HotspotPassword=" + OneLine(ProtectSecret(HotspotPassword)));
            sb.AppendLine("Band=" + Band);
            sb.AppendLine("NetworkPriorityMode=" + NetworkPriorityMode);
            sb.AppendLine("EthernetMetric=" + ClampMetric(EthernetMetric));
            sb.AppendLine("WifiMetric=" + ClampMetric(WifiMetric));
            sb.AppendLine("AutoStart=" + (AutoStart ? "1" : "0"));
            sb.AppendLine("StartMinimized=" + (StartMinimized ? "1" : "0"));
            File.WriteAllText(ConfigPath, sb.ToString(), new UTF8Encoding(false));
        }

        public static int ClampMetric(int value)
        {
            if (value < 1) return 1;
            if (value > 9999) return 9999;
            return value;
        }

        private static string ProtectSecret(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            try
            {
                byte[] data = Encoding.UTF8.GetBytes(plain);
                byte[] enc = ProtectedData.Protect(data, DpapiEntropy, DataProtectionScope.CurrentUser);
                return DpapiPrefix + Convert.ToBase64String(enc);
            }
            catch
            {
                return plain;
            }
        }

        private static string UnprotectSecret(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                return stored; // 兼容旧版本明文配置
            try
            {
                byte[] enc = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
                byte[] data = ProtectedData.Unprotect(enc, DpapiEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch
            {
                return "";
            }
        }

        private static string OneLine(string s)
        {
            if (s == null) return "";
            return s.Replace("\r", "").Replace("\n", "");
        }
    }

    internal static class Wifi
    {
        public static bool Connect(Config cfg, Action<string> log)
        {
            return Connect(cfg, log, false);
        }

        public static bool Connect(Config cfg, Action<string> log, bool forceUpdateProfile)
        {
            string ssid = (cfg.WifiSsid ?? "").Trim();
            if (ssid.Length == 0)
            {
                log("Wi-Fi 名称不能为空");
                return false;
            }
            if (ssid.IndexOf('"') >= 0)
            {
                log("Wi-Fi 名称不能包含双引号");
                return false;
            }

            bool exists = ProfileExists(ssid);
            bool needWriteProfile = !exists || (forceUpdateProfile && !string.IsNullOrEmpty(cfg.WifiPassword));

            if (needWriteProfile)
            {
                if (!exists && string.IsNullOrEmpty(cfg.WifiPassword))
                {
                    log("系统里没有这个 Wi-Fi 的配置且未填写密码，尝试创建开放 Wi-Fi 配置...");
                }
                else if (exists && forceUpdateProfile)
                {
                    log("正在使用配置中的密码更新 Wi-Fi 配置...");
                }

                string xmlPath = Path.Combine(
                    Path.GetTempPath(),
                    "wifi_profile_" + Guid.NewGuid().ToString("N") + ".xml");
                int code;
                string outp;
                try
                {
                    File.WriteAllText(xmlPath, BuildProfileXml(ssid, cfg.WifiPassword), new UTF8Encoding(false));
                    outp = Run("wlan add profile filename=\"" + xmlPath + "\" user=current", out code);
                    log("添加 Wi-Fi 配置(user=current): " + code);
                    if (code != 0)
                    {
                        outp = Run("wlan add profile filename=\"" + xmlPath + "\"", out code);
                        log("添加 Wi-Fi 配置(all users): " + code);
                    }
                }
                finally
                {
                    try { if (File.Exists(xmlPath)) File.Delete(xmlPath); } catch { }
                }

                if (code != 0)
                {
                    log(outp.Trim());
                    return false;
                }
            }

            int rc;
            string res = Run("wlan connect name=\"" + ssid + "\" ssid=\"" + ssid + "\"", out rc);
            log("发起 Wi-Fi 连接: " + rc);
            if (rc != 0)
            {
                log(res.Trim());
                if (res.IndexOf("2150899714", StringComparison.Ordinal) >= 0)
                {
                    log("无线网卡开关已关闭，请先在 Windows 中开启 Wi-Fi 开关");
                    return false;
                }
            }

            for (int i = 0; i < 30; i++)
            {
                Thread.Sleep(1000);
                int c2;
                string o = Run("wlan show interfaces", out c2);
                if (IsConnected(o, ssid))
                {
                    log("Wi-Fi 已连接: " + ssid);
                    return true;
                }
            }

            log("等待 Wi-Fi 连接超时");
            return false;
        }

        private static bool ProfileExists(string ssid)
        {
            int code;
            Run("wlan show profile name=\"" + ssid + "\"", out code);
            return code == 0;
        }

        internal static bool IsConnected(string output, string ssid)
        {
            if (string.IsNullOrEmpty(output) || string.IsNullOrEmpty(ssid))
                return false;

            bool stateKnown = false;
            bool stateConnected = false;
            bool ssidMatched = false;

            foreach (string raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.Length == 0)
                {
                    if (ssidMatched && (!stateKnown || stateConnected))
                        return true;
                    stateKnown = false;
                    stateConnected = false;
                    ssidMatched = false;
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0) continue;

                string key = line.Substring(0, colon).Trim();
                string val = line.Substring(colon + 1).Trim();

                if (string.Equals(key, "State", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(key, "状态", StringComparison.Ordinal))
                {
                    stateKnown = true;
                    stateConnected =
                        string.Equals(val, "connected", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(val, "已连接", StringComparison.Ordinal);
                }
                else if (string.Equals(key, "SSID", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(val, ssid, StringComparison.Ordinal))
                        ssidMatched = true;
                }
            }

            return ssidMatched && (!stateKnown || stateConnected);
        }

        private static string BuildProfileXml(string ssid, string password)
        {
            string s = XmlEscape(ssid);
            string p = XmlEscape(password ?? "");
            string auth;
            string key = "";
            if (string.IsNullOrEmpty(password))
            {
                auth = "<authentication>open</authentication><encryption>none</encryption>";
            }
            else
            {
                auth = "<authentication>WPA2PSK</authentication><encryption>AES</encryption>";
                key = "<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>" +
                      p + "</keyMaterial></sharedKey>";
            }

            return "<?xml version=\"1.0\"?>\r\n" +
                "<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">" +
                "<name>" + s + "</name>" +
                "<SSIDConfig><SSID><name>" + s + "</name></SSID></SSIDConfig>" +
                "<connectionType>ESS</connectionType>" +
                "<connectionMode>auto</connectionMode>" +
                "<MSM><security><authEncryption>" + auth + "<useOneX>false</useOneX></authEncryption>" +
                key + "</security></MSM></WLANProfile>";
        }

        private static string XmlEscape(string s)
        {
            return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                    .Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        private static string Run(string args, out int exitCode)
        {
            bool timedOut;
            string output = ProcessUtil.Run(
                Path.Combine(Environment.SystemDirectory, "netsh.exe"),
                args, 15000, out exitCode, out timedOut);
            if (timedOut)
                return "netsh 执行超时";
            return output;
        }
    }

    internal static class Hotspot
    {
        public static bool Start(Config cfg, Action<string> log)
        {
            try
            {
                if (string.IsNullOrEmpty(cfg.HotspotSsid) || Encoding.UTF8.GetByteCount(cfg.HotspotSsid) > 32)
                {
                    log("热点名称不能为空，且 UTF-8 长度不能超过 32 字节");
                    return false;
                }
                if (cfg.HotspotPassword == null || cfg.HotspotPassword.Length < 8 || cfg.HotspotPassword.Length > 63)
                {
                    log("热点密码长度需为 8 到 63 位");
                    return false;
                }

                var profile = GetUpstreamProfile();
                if (profile == null)
                {
                    log("没有可用的 Internet 连接");
                    return false;
                }

                var mgr = NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                var ap = mgr.GetCurrentAccessPointConfiguration();

                TetheringWiFiBand desiredBand;
                if (cfg.Band == 0) desiredBand = TetheringWiFiBand.TwoPointFourGigahertz;
                else if (cfg.Band == 1) desiredBand = TetheringWiFiBand.FiveGigahertz;
                else desiredBand = TetheringWiFiBand.Auto;

                bool sameSsid = string.Equals(ap.Ssid ?? "", cfg.HotspotSsid, StringComparison.Ordinal);
                bool samePwd = string.Equals(ap.Passphrase ?? "", cfg.HotspotPassword, StringComparison.Ordinal);
                bool sameBand = ap.Band == desiredBand;

                if (mgr.TetheringOperationalState == TetheringOperationalState.On)
                {
                    if (sameSsid && samePwd && sameBand)
                    {
                        DisableNoConnectionsTimeout(log);
                        log("热点已开启，配置一致");
                        return true;
                    }

                    log("热点已开启但配置不一致，正在重启热点...");
                    var stopOp = mgr.StopTetheringAsync();
                    WaitOperation(stopOp, "关闭热点超时");
                    var stopResult = stopOp.GetResults();
                    if (stopResult.Status.ToString() != "Success")
                    {
                        log("关闭旧热点失败: " + stopResult.Status);
                        return false;
                    }
                    ap = mgr.GetCurrentAccessPointConfiguration();
                }

                ap.Ssid = cfg.HotspotSsid;
                ap.Passphrase = cfg.HotspotPassword;
                ap.Band = desiredBand;

                var cfgOp = mgr.ConfigureAccessPointAsync(ap);
                WaitAction(cfgOp);

                var startOp = mgr.StartTetheringAsync();
                WaitOperation(startOp, "开启热点超时");
                var startResult = startOp.GetResults();
                if (startResult.Status.ToString() != "Success")
                {
                    log("开启热点失败: " + startResult.Status);
                    return false;
                }

                DisableNoConnectionsTimeout(log);
                log("热点已开启: " + cfg.HotspotSsid);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                log("热点异常: 拒绝访问。请右键“以管理员身份运行”本程序，或先在 Windows 设置中手动开启一次热点。");
                return false;
            }
            catch (Exception ex)
            {
                log("热点异常: " + ex.Message);
                return false;
            }
        }

        private static ConnectionProfile GetUpstreamProfile()
        {
            ConnectionProfile fallback = NetworkInformation.GetInternetConnectionProfile();
            try
            {
                foreach (var p in NetworkInformation.GetConnectionProfiles())
                {
                    if (p.NetworkAdapter != null && p.NetworkAdapter.IanaInterfaceType == 6 &&
                        p.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess)
                    {
                        return p;
                    }
                }
            }
            catch { }
            return fallback;
        }

        private static void DisableNoConnectionsTimeout(Action<string> log)
        {
            try
            {
                NetworkOperatorTetheringManager.DisableNoConnectionsTimeout();
                log("已禁用无连接自动关闭");
            }
            catch (Exception ex)
            {
                log("禁用无连接自动关闭失败: " + ex.Message);
            }
        }

        private static void WaitAction(IAsyncAction op)
        {
            var sw = Stopwatch.StartNew();
            while (op.Status == AsyncStatus.Started && sw.ElapsedMilliseconds < 30000)
                Thread.Sleep(50);
            if (op.Status == AsyncStatus.Started)
                throw new TimeoutException("配置热点超时");
            op.GetResults();
        }

        private static void WaitOperation<T>(IAsyncOperation<T> op, string timeoutMessage)
        {
            var sw = Stopwatch.StartNew();
            while (op.Status == AsyncStatus.Started && sw.ElapsedMilliseconds < 30000)
                Thread.Sleep(50);
            if (op.Status == AsyncStatus.Started)
                throw new TimeoutException(timeoutMessage);
        }
    }

    internal static class NetworkPriority
    {
        public const int ModeSystemAuto = 0;
        public const int ModeEthernetFirst = 1;
        public const int ModeWifiFirst = 2;
        public const int ModeCustom = 3;

        public const int PresetHighMetric = 10;
        public const int PresetLowMetric = 500;

        private const ushort AF_INET = 2;
        private const ushort AF_INET6 = 23;
        private const uint ERROR_NOT_FOUND = 1168;

        private static readonly string[] VirtualKeywords = new string[]
        {
            "wi-fi direct", "virtual", "hosted network", "hyper-v", "vmware",
            "virtualbox", "vbox", "wsl", "tap-", "tap ", "wintun", "wireguard",
            "tailscale", "zerotier", "openvpn", "clash", "mihomo", "sing-box",
            "bluetooth", "km-test", "loopback", "npcap", "wan miniport",
            "ras async", "microsoft kernel debug", "teredo", "isatap", "6to4", "pseudo"
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct MIB_IPINTERFACE_ROW
        {
            public ushort Family;
            public ulong InterfaceLuid;
            public uint InterfaceIndex;
            public uint MaxReassemblySize;
            public ulong InterfaceIdentifier;
            public uint MinRouterAdvertisementInterval;
            public uint MaxRouterAdvertisementInterval;
            public byte AdvertisingEnabled;
            public byte ForwardingEnabled;
            public byte WeakHostSend;
            public byte WeakHostReceive;
            public byte UseAutomaticMetric;
            public byte UseNeighborUnreachabilityDetection;
            public byte ManagedAddressConfigurationSupported;
            public byte OtherStatefulConfigurationSupported;
            public byte AdvertiseDefaultRoute;
            public int RouterDiscoveryBehavior;
            public uint DadTransmits;
            public uint BaseReachableTime;
            public uint RetransmitTime;
            public uint PathMtuDiscoveryTimeout;
            public int LinkLocalAddressBehavior;
            public uint LinkLocalAddressTimeout;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public uint[] ZoneIndices;
            public uint SitePrefixLength;
            public uint Metric;
            public uint NlMtu;
            public byte Connected;
            public byte SupportsWakeUpPatterns;
            public byte SupportsNeighborDiscovery;
            public byte SupportsRouterDiscovery;
            public uint ReachableTime;
            public byte TransmitOffload;
            public byte ReceiveOffload;
            public byte DisableDefaultRoutes;
        }

        [DllImport("iphlpapi.dll")]
        private static extern void InitializeIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

        [DllImport("iphlpapi.dll")]
        private static extern uint GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

        [DllImport("iphlpapi.dll")]
        private static extern uint SetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

        internal sealed class AdapterEntry
        {
            public string Name;
            public string Description;
            public bool IsEthernet;
            public bool IsWifi;
            public int IPv4Index;
            public int IPv6Index;
        }

        internal static bool IsVirtualAdapter(string name, string description)
        {
            string combined = ((name ?? "") + " " + (description ?? "")).ToLowerInvariant();
            foreach (string kw in VirtualKeywords)
            {
                if (combined.IndexOf(kw, StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        internal static List<AdapterEntry> GetPhysicalAdapters()
        {
            var result = new List<AdapterEntry>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                bool isEth =
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetFx;
                bool isWifi = ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                if (!isEth && !isWifi)
                    continue;
                if (IsVirtualAdapter(ni.Name, ni.Description))
                    continue;

                int v4 = -1;
                int v6 = -1;
                try
                {
                    IPInterfaceProperties props = ni.GetIPProperties();
                    try
                    {
                        IPv4InterfaceProperties p4 = props.GetIPv4Properties();
                        if (p4 != null) v4 = p4.Index;
                    }
                    catch { }
                    try
                    {
                        IPv6InterfaceProperties p6 = props.GetIPv6Properties();
                        if (p6 != null) v6 = p6.Index;
                    }
                    catch { }
                }
                catch { }

                if (v4 <= 0 && v6 <= 0)
                    continue;

                var entry = new AdapterEntry();
                entry.Name = ni.Name;
                entry.Description = ni.Description;
                entry.IsEthernet = isEth;
                entry.IsWifi = isWifi;
                entry.IPv4Index = v4;
                entry.IPv6Index = v6;
                result.Add(entry);
            }
            return result;
        }

        public static void ResolveMetrics(Config cfg, out bool autoMetric, out int ethMetric, out int wifiMetric, out string label)
        {
            switch (cfg.NetworkPriorityMode)
            {
                case ModeSystemAuto:
                    autoMetric = true;
                    ethMetric = 0;
                    wifiMetric = 0;
                    label = "系统默认（自动跃点）";
                    break;
                case ModeWifiFirst:
                    autoMetric = false;
                    ethMetric = PresetLowMetric;
                    wifiMetric = PresetHighMetric;
                    label = "Wi-Fi 优先";
                    break;
                case ModeCustom:
                    autoMetric = false;
                    ethMetric = Config.ClampMetric(cfg.EthernetMetric);
                    wifiMetric = Config.ClampMetric(cfg.WifiMetric);
                    label = "自定义跃点数";
                    break;
                default:
                    autoMetric = false;
                    ethMetric = PresetHighMetric;
                    wifiMetric = PresetLowMetric;
                    label = "有线优先";
                    break;
            }
        }

        public static bool Apply(Config cfg, Action<string> log)
        {
            try
            {
                bool autoMetric;
                int ethMetric;
                int wifiMetric;
                string modeLabel;
                ResolveMetrics(cfg, out autoMetric, out ethMetric, out wifiMetric, out modeLabel);

                List<AdapterEntry> adapters = GetPhysicalAdapters();
                if (adapters.Count == 0)
                {
                    log("网络优先级: 未找到物理有线或 Wi-Fi 网卡");
                    return false;
                }

                bool allOk = true;
                var summary = new List<string>();
                foreach (AdapterEntry a in adapters)
                {
                    int targetMetric = a.IsEthernet ? ethMetric : wifiMetric;
                    bool ok4 = true;
                    bool ok6 = true;
                    uint err4 = 0;
                    uint err6 = 0;

                    if (a.IPv4Index > 0)
                    {
                        err4 = SetMetric((uint)a.IPv4Index, AF_INET, autoMetric, (uint)targetMetric);
                        ok4 = (err4 == 0 || err4 == ERROR_NOT_FOUND);
                    }
                    if (a.IPv6Index > 0)
                    {
                        err6 = SetMetric((uint)a.IPv6Index, AF_INET6, autoMetric, (uint)targetMetric);
                        ok6 = (err6 == 0 || err6 == ERROR_NOT_FOUND);
                    }

                    if (ok4 && ok6)
                    {
                        summary.Add(a.Name + "=" + (autoMetric ? "自动" : targetMetric.ToString()));
                    }
                    else
                    {
                        allOk = false;
                        log("设置网卡跃点数失败 (" + a.Name + "): IPv4=" + err4 + ", IPv6=" + err6);
                    }
                }

                if (summary.Count > 0)
                {
                    log("网络优先级已应用 [" + modeLabel + "]: " + string.Join(", ", summary.ToArray()));
                }
                return allOk;
            }
            catch (Exception ex)
            {
                log("设置网络优先级异常: " + ex.Message);
                return false;
            }
        }

        public static string DescribeAdapters()
        {
            var sb = new StringBuilder();
            foreach (AdapterEntry a in GetPhysicalAdapters())
            {
                string kind = a.IsEthernet ? "Ethernet" : "Wi-Fi";
                string v4 = a.IPv4Index > 0 ? FormatCurrentMetric((uint)a.IPv4Index, AF_INET) : "n/a";
                string v6 = a.IPv6Index > 0 ? FormatCurrentMetric((uint)a.IPv6Index, AF_INET6) : "n/a";
                sb.AppendLine(a.Name + " (" + kind + ", " + a.Description + "): IPv4=" + v4 + ", IPv6=" + v6);
            }
            return sb.ToString().TrimEnd();
        }

        private static string FormatCurrentMetric(uint ifIndex, ushort family)
        {
            MIB_IPINTERFACE_ROW row = new MIB_IPINTERFACE_ROW();
            row.ZoneIndices = new uint[16];
            InitializeIpInterfaceEntry(ref row);
            row.Family = family;
            row.InterfaceIndex = ifIndex;
            uint rc = GetIpInterfaceEntry(ref row);
            if (rc != 0) return "err:" + rc;
            return (row.UseAutomaticMetric != 0 ? "auto(" : "manual(") + row.Metric + ")";
        }

        private static uint SetMetric(uint ifIndex, ushort family, bool autoMetric, uint metric)
        {
            MIB_IPINTERFACE_ROW row = new MIB_IPINTERFACE_ROW();
            row.ZoneIndices = new uint[16];
            InitializeIpInterfaceEntry(ref row);
            row.Family = family;
            row.InterfaceIndex = ifIndex;

            uint rc = GetIpInterfaceEntry(ref row);
            if (rc != 0)
                return rc;

            // Win32 SetIpInterfaceEntry requires SitePrefixLength == 0 for IPv4.
            if (family == AF_INET)
                row.SitePrefixLength = 0;

            if (autoMetric)
            {
                row.UseAutomaticMetric = 1;
                row.Metric = 0;
            }
            else
            {
                row.UseAutomaticMetric = 0;
                row.Metric = metric;
            }

            return SetIpInterfaceEntry(ref row);
        }
    }

    internal sealed class SettingsForm : Form
    {
        private readonly Icon _formIcon;
        private int _customEthMetric;
        private int _customWifiMetric;
        private bool _updatingPriorityUi;

        public TextBox TxtWifiSsid;
        public TextBox TxtWifiPwd;
        public TextBox TxtHotspotSsid;
        public TextBox TxtHotspotPwd;
        public TextBox TxtLog;
        public ComboBox CmbBand;
        public ComboBox CmbPriority;
        public NumericUpDown NumEthMetric;
        public NumericUpDown NumWifiMetric;
        public Label LblMetricHint;
        public CheckBox ChkAutoStart;
        public CheckBox ChkMinimized;
        public Button BtnSave;
        public Button BtnRun;
        public Button BtnHide;

        public event EventHandler SaveClicked;
        public event EventHandler RunClicked;

        public SettingsForm(Config cfg)
        {
            SuspendLayout();

            _customEthMetric = Config.ClampMetric(cfg.EthernetMetric);
            _customWifiMetric = Config.ClampMetric(cfg.WifiMetric);

            Text = "Wi-Fi 热点自启";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            _formIcon = AppIcon.Load();
            Icon = _formIcon;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = false;
            ClientSize = new Size(640, 570);

            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 3;
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var grid = new TableLayoutPanel();
            grid.AutoSize = true;
            grid.Dock = DockStyle.Top;
            grid.ColumnCount = 2;
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            grid.Padding = new Padding(10, 10, 10, 0);
            root.Controls.Add(grid, 0, 0);

            TxtWifiSsid = AddText(grid, 0, "Wi-Fi 名称", cfg.WifiSsid);
            TxtWifiPwd = AddText(grid, 1, "Wi-Fi 密码", cfg.WifiPassword);
            TxtWifiPwd.UseSystemPasswordChar = true;
            TxtHotspotSsid = AddText(grid, 2, "热点名称", cfg.HotspotSsid);
            TxtHotspotPwd = AddText(grid, 3, "热点密码", cfg.HotspotPassword);
            TxtHotspotPwd.UseSystemPasswordChar = true;

            CmbBand = new ComboBox();
            CmbBand.DropDownStyle = ComboBoxStyle.DropDownList;
            CmbBand.Items.AddRange(new object[] { "5 GHz（推荐）", "2.4 GHz", "自动" });
            CmbBand.SelectedIndex = cfg.Band == 0 ? 1 : (cfg.Band == 2 ? 2 : 0);
            CmbBand.Dock = DockStyle.Fill;
            CmbBand.Margin = new Padding(3, 4, 3, 4);
            AddRow(grid, 4, "频段", CmbBand);

            CmbPriority = new ComboBox();
            CmbPriority.DropDownStyle = ComboBoxStyle.DropDownList;
            CmbPriority.Items.AddRange(new object[]
            {
                "有线优先（推荐）",
                "Wi-Fi 优先",
                "自定义跃点数",
                "系统默认（自动跃点）"
            });
            CmbPriority.SelectedIndex = PriorityModeToIndex(cfg.NetworkPriorityMode);
            CmbPriority.Dock = DockStyle.Fill;
            CmbPriority.Margin = new Padding(3, 4, 3, 4);
            AddRow(grid, 5, "网络优先级", CmbPriority);

            var metricPanel = new FlowLayoutPanel();
            metricPanel.AutoSize = true;
            metricPanel.WrapContents = false;
            metricPanel.Dock = DockStyle.Fill;
            metricPanel.Margin = new Padding(0, 2, 0, 2);

            var lblEth = new Label();
            lblEth.Text = "有线";
            lblEth.AutoSize = true;
            lblEth.Margin = new Padding(3, 6, 4, 3);
            metricPanel.Controls.Add(lblEth);

            NumEthMetric = CreateMetricNumeric(_customEthMetric);
            metricPanel.Controls.Add(NumEthMetric);

            var lblWifi = new Label();
            lblWifi.Text = "Wi-Fi";
            lblWifi.AutoSize = true;
            lblWifi.Margin = new Padding(12, 6, 4, 3);
            metricPanel.Controls.Add(lblWifi);

            NumWifiMetric = CreateMetricNumeric(_customWifiMetric);
            metricPanel.Controls.Add(NumWifiMetric);

            LblMetricHint = new Label();
            LblMetricHint.AutoSize = true;
            LblMetricHint.ForeColor = SystemColors.GrayText;
            LblMetricHint.Margin = new Padding(10, 6, 3, 3);
            metricPanel.Controls.Add(LblMetricHint);

            AddRow(grid, 6, "接口跃点数", metricPanel);

            CmbPriority.SelectedIndexChanged += delegate { UpdatePriorityControls(); };
            NumEthMetric.ValueChanged += delegate
            {
                if (!_updatingPriorityUi && GetSelectedPriorityMode() == NetworkPriority.ModeCustom)
                    _customEthMetric = (int)NumEthMetric.Value;
            };
            NumWifiMetric.ValueChanged += delegate
            {
                if (!_updatingPriorityUi && GetSelectedPriorityMode() == NetworkPriority.ModeCustom)
                    _customWifiMetric = (int)NumWifiMetric.Value;
            };
            UpdatePriorityControls();

            ChkAutoStart = new CheckBox();
            ChkAutoStart.Text = "开机自动启动（登录后）";
            ChkAutoStart.AutoSize = true;
            ChkAutoStart.Checked = cfg.AutoStart;
            AddRow(grid, 7, "", ChkAutoStart);

            ChkMinimized = new CheckBox();
            ChkMinimized.Text = "启动后最小化到托盘";
            ChkMinimized.AutoSize = true;
            ChkMinimized.Checked = cfg.StartMinimized;
            AddRow(grid, 8, "", ChkMinimized);

            TxtLog = new TextBox();
            TxtLog.Multiline = true;
            TxtLog.ReadOnly = true;
            TxtLog.ScrollBars = ScrollBars.Vertical;
            TxtLog.Dock = DockStyle.Fill;
            TxtLog.Font = new Font("Consolas", 8.5F);
            TxtLog.Margin = new Padding(10, 4, 10, 4);
            root.Controls.Add(TxtLog, 0, 1);

            var buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.AutoSize = true;
            buttons.WrapContents = false;
            buttons.FlowDirection = FlowDirection.RightToLeft;
            buttons.Padding = new Padding(8, 6, 8, 8);
            root.Controls.Add(buttons, 0, 2);

            BtnSave = CreateButton("保存", 80);
            BtnSave.Click += delegate { if (SaveClicked != null) SaveClicked(this, EventArgs.Empty); };
            buttons.Controls.Add(BtnSave);

            BtnRun = CreateButton("立即连接并开热点", 150);
            BtnRun.Click += delegate { if (RunClicked != null) RunClicked(this, EventArgs.Empty); };
            buttons.Controls.Add(BtnRun);

            BtnHide = CreateButton("隐藏到托盘", 100);
            BtnHide.Click += delegate { Hide(); };
            buttons.Controls.Add(BtnHide);

            AcceptButton = BtnSave;
            ResumeLayout(false);
            PerformLayout();
        }

        private static Button CreateButton(string text, int minWidth)
        {
            var btn = new Button();
            btn.Text = text;
            btn.AutoSize = true;
            btn.AutoSizeMode = AutoSizeMode.GrowOnly;
            btn.MinimumSize = new Size(minWidth, 28);
            btn.Padding = new Padding(6, 2, 6, 2);
            return btn;
        }

        private static TextBox AddText(TableLayoutPanel t, int row, string label, string value)
        {
            var tb = new TextBox();
            tb.Text = value ?? "";
            tb.Dock = DockStyle.Fill;
            tb.Margin = new Padding(3, 4, 3, 4);
            AddRow(t, row, label, tb);
            return tb;
        }

        private static void AddRow(TableLayoutPanel t, int row, string label, Control c)
        {
            t.RowCount = row + 1;
            t.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var lbl = new Label();
            lbl.Text = label;
            lbl.AutoSize = true;
            lbl.Anchor = AnchorStyles.Left;
            lbl.Margin = new Padding(3, 7, 10, 4);
            t.Controls.Add(lbl, 0, row);
            t.Controls.Add(c, 1, row);
        }

        private static NumericUpDown CreateMetricNumeric(int value)
        {
            var num = new NumericUpDown();
            num.Minimum = 1;
            num.Maximum = 9999;
            num.Width = 72;
            num.Value = Config.ClampMetric(value);
            num.Margin = new Padding(0, 3, 0, 3);
            return num;
        }

        private static int PriorityModeToIndex(int mode)
        {
            switch (mode)
            {
                case NetworkPriority.ModeWifiFirst: return 1;
                case NetworkPriority.ModeCustom: return 2;
                case NetworkPriority.ModeSystemAuto: return 3;
                default: return 0;
            }
        }

        private int GetSelectedPriorityMode()
        {
            switch (CmbPriority.SelectedIndex)
            {
                case 1: return NetworkPriority.ModeWifiFirst;
                case 2: return NetworkPriority.ModeCustom;
                case 3: return NetworkPriority.ModeSystemAuto;
                default: return NetworkPriority.ModeEthernetFirst;
            }
        }

        private void UpdatePriorityControls()
        {
            _updatingPriorityUi = true;
            try
            {
                int mode = GetSelectedPriorityMode();
                if (mode == NetworkPriority.ModeEthernetFirst)
                {
                    NumEthMetric.Value = NetworkPriority.PresetHighMetric;
                    NumWifiMetric.Value = NetworkPriority.PresetLowMetric;
                    NumEthMetric.Enabled = false;
                    NumWifiMetric.Enabled = false;
                    LblMetricHint.Text = "（数值越小优先级越高）";
                }
                else if (mode == NetworkPriority.ModeWifiFirst)
                {
                    NumEthMetric.Value = NetworkPriority.PresetLowMetric;
                    NumWifiMetric.Value = NetworkPriority.PresetHighMetric;
                    NumEthMetric.Enabled = false;
                    NumWifiMetric.Enabled = false;
                    LblMetricHint.Text = "（数值越小优先级越高）";
                }
                else if (mode == NetworkPriority.ModeCustom)
                {
                    NumEthMetric.Value = Config.ClampMetric(_customEthMetric);
                    NumWifiMetric.Value = Config.ClampMetric(_customWifiMetric);
                    NumEthMetric.Enabled = true;
                    NumWifiMetric.Enabled = true;
                    LblMetricHint.Text = "（1–9999，越小优先级越高）";
                }
                else
                {
                    NumEthMetric.Enabled = false;
                    NumWifiMetric.Enabled = false;
                    LblMetricHint.Text = "（由 Windows 自动计算跃点数）";
                }
            }
            finally
            {
                _updatingPriorityUi = false;
            }
        }

        public void ReadInto(Config c)
        {
            c.WifiSsid = TxtWifiSsid.Text.Trim();
            c.WifiPassword = TxtWifiPwd.Text;
            c.HotspotSsid = TxtHotspotSsid.Text.Trim();
            c.HotspotPassword = TxtHotspotPwd.Text;
            c.Band = CmbBand.SelectedIndex == 1 ? 0 : (CmbBand.SelectedIndex == 2 ? 2 : 1);
            c.NetworkPriorityMode = GetSelectedPriorityMode();
            if (c.NetworkPriorityMode == NetworkPriority.ModeCustom)
            {
                _customEthMetric = (int)NumEthMetric.Value;
                _customWifiMetric = (int)NumWifiMetric.Value;
            }
            c.EthernetMetric = Config.ClampMetric(_customEthMetric);
            c.WifiMetric = Config.ClampMetric(_customWifiMetric);
            c.AutoStart = ChkAutoStart.Checked;
            c.StartMinimized = ChkMinimized.Checked;
        }

        public void AppendLog(string line)
        {
            if (TxtLog.TextLength > 120000) TxtLog.Clear();
            TxtLog.AppendText(line + "\r\n");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && _formIcon != null)
            {
                _formIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private readonly Config _config;
        private readonly Icon _trayIcon;
        private readonly NotifyIcon _tray;
        private readonly bool _autostart;
        private readonly object _logLock = new object();
        private readonly object _trayLock = new object();
        private SettingsForm _form;
        private int _running;
        private bool _exiting;

        public TrayApp(bool autostart)
        {
            bool hasConfig = File.Exists(Config.ConfigPath);
            _config = Config.Load();
            _autostart = autostart;

            try
            {
                var fi = new FileInfo(Config.LogPath);
                if (fi.Exists && fi.Length > 512 * 1024)
                    File.WriteAllText(Config.LogPath, "");
            }
            catch { }

            _trayIcon = AppIcon.Load();
            _tray = new NotifyIcon();
            _tray.Icon = _trayIcon;
            _tray.Text = "Wi-Fi 热点自启";
            _tray.Visible = true;

            var menu = new ContextMenuStrip();
            menu.Items.Add("打开设置", null, delegate { ShowForm(); });
            menu.Items.Add("立即连接并开热点", null, delegate { RunAutomation(); });
            menu.Items.Add("查看日志", null, delegate
            {
                try { Process.Start("notepad.exe", Config.LogPath); } catch { }
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitApp(); });
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += delegate { ShowForm(); };

            Log("程序启动" + (_autostart ? "（开机自启）" : ""));

            if (_autostart)
            {
                if (!_config.StartMinimized)
                    ShowForm();
                RunAutomation();
            }
            else if (hasConfig && _config.StartMinimized)
            {
                ShowBalloon(2000, "Wi-Fi 热点自启", "已在托盘运行，双击图标打开设置", ToolTipIcon.Info);
            }
            else
            {
                ShowForm();
            }
        }

        private void ShowBalloon(int timeout, string title, string text, ToolTipIcon icon)
        {
            lock (_trayLock)
            {
                if (_exiting || _tray == null || !_tray.Visible)
                    return;
                try
                {
                    _tray.ShowBalloonTip(timeout, title, text, icon);
                }
                catch { }
            }
        }

        private void ShowForm()
        {
            if (_form == null || _form.IsDisposed)
            {
                _form = new SettingsForm(_config);
                _form.SaveClicked += delegate
                {
                    _form.ReadInto(_config);
                    _config.Save();
                    UpdateAutoStart();
                    NetworkPriority.Apply(_config, Log);
                    Log("设置已保存");
                };
                _form.RunClicked += delegate
                {
                    _form.ReadInto(_config);
                    _config.Save();
                    UpdateAutoStart();
                    Log("设置已保存");
                    RunAutomation();
                };
                _form.FormClosing += delegate(object sender, FormClosingEventArgs e)
                {
                    if (e.CloseReason == CloseReason.UserClosing)
                    {
                        e.Cancel = true;
                        _form.Hide();
                        ShowBalloon(2000, "Wi-Fi 热点", "已最小化到托盘", ToolTipIcon.Info);
                    }
                };
            }

            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized)
                _form.WindowState = FormWindowState.Normal;
            _form.Activate();
        }

        private const string TaskName = "WifiHotspotAuto";

        private void UpdateAutoStart()
        {
            try
            {
                if (_config.AutoStart)
                {
                    string escapedExe = Application.ExecutablePath.Replace("\"", "\\\"");
                    string tr = "\\\"" + escapedExe + "\\\" --autostart";
                    RunSchtasks("/create /tn \"" + TaskName + "\" /tr \"" + tr +
                                "\" /sc onlogon /rl highest /it /delay 0000:10 /f");
                    Log("已创建开机任务: " + TaskName);
                }
                else
                {
                    try
                    {
                        RunSchtasks("/delete /tn \"" + TaskName + "\" /f");
                        Log("已删除开机任务");
                    }
                    catch (Exception ex)
                    {
                        if (ex.Message.IndexOf("找不到", StringComparison.OrdinalIgnoreCase) < 0 &&
                            ex.Message.IndexOf("cannot find", StringComparison.OrdinalIgnoreCase) < 0)
                            throw;
                    }
                }

                // 清理旧版本写入的 Run 项
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key != null) key.DeleteValue("WifiHotspotAuto", false);
                }
            }
            catch (Exception ex)
            {
                Log("设置开机自启失败: " + ex.Message);
                MessageBox.Show("设置开机自启失败: " + ex.Message, "Wi-Fi 热点自启",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void RunSchtasks(string args)
        {
            int exitCode;
            bool timedOut;
            string output = ProcessUtil.Run(
                Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                args, 15000, out exitCode, out timedOut);
            if (timedOut)
                throw new TimeoutException("schtasks 超时（可能需要交互输入密码）");
            if (exitCode != 0)
                throw new Exception(output.Trim());
        }

        private void RunAutomation()
        {
            if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            {
                Log("正在执行，请稍候...");
                return;
            }

            Config cfg = _config.Clone();
            var t = new Thread(delegate()
            {
                try
                {
                    Log("===== 开始 =====");
                    if (_autostart)
                    {
                        Log("等待系统网络就绪...");
                        Thread.Sleep(5000);
                    }

                    string wifiSsid = (cfg.WifiSsid ?? "").Trim();
                    if (wifiSsid.Length == 0)
                    {
                        Log("未配置 Wi-Fi 名称，跳过 Wi-Fi 连接，直接使用当前网络连接");
                    }
                    else
                    {
                        bool wifiOk = false;
                        for (int attempt = 1; attempt <= 3 && !wifiOk; attempt++)
                        {
                            if (attempt > 1)
                            {
                                Log("第 " + attempt + " 次重试 Wi-Fi...");
                                Thread.Sleep(10000);
                            }
                            Log("连接 Wi-Fi: " + wifiSsid);
                            wifiOk = Wifi.Connect(cfg, Log, attempt > 1);
                        }
                        if (!wifiOk)
                        {
                            Log("Wi-Fi 连接失败，停止");
                            ShowBalloon(5000, "Wi-Fi 热点",
                                "Wi-Fi 连接失败，请查看日志", ToolTipIcon.Error);
                            return;
                        }
                        Thread.Sleep(2000);
                    }

                    NetworkPriority.Apply(cfg, Log);

                    bool hotspotOk = false;
                    for (int attempt = 1; attempt <= 3 && !hotspotOk; attempt++)
                    {
                        if (attempt > 1)
                        {
                            Log("第 " + attempt + " 次重试热点...");
                            Thread.Sleep(5000);
                        }
                        Log("开启热点: " + cfg.HotspotSsid);
                        hotspotOk = Hotspot.Start(cfg, Log);
                    }
                    if (!hotspotOk)
                    {
                        Log("热点开启失败，停止");
                        ShowBalloon(5000, "Wi-Fi 热点",
                            "热点开启失败，请查看日志", ToolTipIcon.Error);
                        return;
                    }

                    Log("===== 完成 =====");
                    ShowBalloon(3000, "Wi-Fi 热点",
                        wifiSsid.Length == 0 ? "已开启热点" : "已连接 Wi-Fi 并开启热点",
                        ToolTipIcon.Info);
                }
                catch (Exception ex)
                {
                    Log("未处理异常: " + ex);
                }
                finally
                {
                    Interlocked.Exchange(ref _running, 0);
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public void Log(string msg)
        {
            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg;
            lock (_logLock)
            {
                try
                {
                    File.AppendAllText(Config.LogPath, line + "\r\n", new UTF8Encoding(false));
                }
                catch
                {
                    try
                    {
                        File.AppendAllText(Path.Combine(Application.StartupPath, "log.txt"),
                            line + "\r\n", new UTF8Encoding(false));
                    }
                    catch { }
                }
            }

            SettingsForm form = _form;
            if (form != null && !form.IsDisposed && form.IsHandleCreated)
            {
                try
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        if (!form.IsDisposed) form.AppendLog(line);
                    }));
                }
                catch { }
            }
        }

        private void ExitApp()
        {
            DisposeTray();
            ExitThread();
        }

        private void DisposeTray()
        {
            lock (_trayLock)
            {
                _exiting = true;
                try
                {
                    if (_tray != null)
                    {
                        _tray.Visible = false;
                        _tray.Dispose();
                    }
                }
                catch { }
                try
                {
                    if (_trayIcon != null) _trayIcon.Dispose();
                }
                catch { }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeTray();
            }
            base.Dispose(disposing);
        }
    }
}
