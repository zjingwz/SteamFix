﻿// SteamFix - 修复 Steam「无法连接到内容服务器」
// 编译: csc /target:exe /out:SteamFix.exe SteamFix.cs
// 运行环境: Windows 10/11 自带 .NET Framework 4.x, 免安装
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

[assembly: AssemblyVersion("1.1.0.0")]
[assembly: AssemblyFileVersion("1.1.0.0")]

namespace SteamFix
{
    internal class Candidate
    {
        public string Host;
        public string IP;
        public bool TcpOk;
        public int HttpStatus;
        public int ResponseMs;
        public bool HttpOk
        {
            get
            {
                return (HttpStatus >= 200 && HttpStatus < 300)
                    || HttpStatus == 301 || HttpStatus == 302 || HttpStatus == 303
                    || HttpStatus == 307 || HttpStatus == 308;
            }
        }
    }

    internal static class Program
    {
        private const string Ver = "1.1";
        private const string BeginMark = "# === SteamFix BEGIN (Steam CDN hosts) ===";
        private const string EndMark = "# === SteamFix END ===";
        private const int ConnectTimeoutMs = 2500;
        private const int ReadTimeoutMs = 3500;
        private const int MaxIPsPerHost = 30;
        private const int KeepPerHost = 2;

        private static bool DryRun;
        private static bool NoPause;
        private static bool DoRestore;
        private static string HostsFileOverride;
        private static string DataDir;
        private static readonly List<string> Log = new List<string>();

        private static readonly string[] CdnHosts = new string[]
        {
            "dl.steam.clngaa.com",
            "dl1.steam.clngaa.com",
            "st.dl.eccdnx.com",
            "xz.pphimalayanrt.com",
            "gstore.val.manlaxy.com",
            "gstore.val.smogfly.com"
        };

        private static readonly string[] DnsServers = new string[]
        {
            "223.5.5.5", "119.29.29.29", "180.76.76.76", "114.114.114.114"
        };

        // 备用种子(会实测过滤, 仅当公共 DNS 查不到时用)
        private static readonly string[] SeedPairs = new string[]
        {
            "dl.steam.clngaa.com=119.167.224.55,119.167.224.37,113.240.64.24",
            "dl1.steam.clngaa.com=36.99.183.119,27.18.13.139",
            "st.dl.eccdnx.com=125.44.162.112,125.44.162.149,221.204.95.143",
            "xz.pphimalayanrt.com=140.249.156.175,140.249.157.5",
            "gstore.val.manlaxy.com=140.249.156.196,140.249.156.190",
            "gstore.val.smogfly.com=140.249.156.196,140.249.156.190"
        };

        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.Default;
            try { Console.Title = "SteamFix v" + Ver + " - Steam 下载修复工具"; }
            catch { }
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteamFix");
            return Run(args, dir, IsAdmin, RunCommand);
        }

        internal static int Run(string[] args, string dataDir, Func<bool> isAdmin, Func<ProcessStartInfo, int, int> runCommand)
        {
            DryRun = NoPause = DoRestore = false;
            HostsFileOverride = null;
            DataDir = dataDir;
            Log.Clear();

            foreach (string a in args)
            {
                string t = a.Trim().ToLowerInvariant();
                if (t == "--dry-run" || t == "-n") DryRun = true;
                else if (t == "--nopause") NoPause = true;
                else if (t == "--restore" || t == "-r") DoRestore = true;
                else if (t.StartsWith("--hosts-file=")) HostsFileOverride = a.Substring(13).Trim('"');
                else if (t == "--help" || t == "-h" || t == "/?") { Help(); return 0; }
            }

            Banner();

            try
            {
                if (!DryRun && HostsFileOverride == null && !isAdmin())
                    return RunElevated(runCommand);

                if (DoRestore)
                {
                    int removed = UpdateHosts(HostsPath(), DataDir, null, DryRun);
                    if (removed == 0)
                        Say("hosts 里没有找到本工具添加的条目, 未修改。", ConsoleColor.Gray);
                    else if (DryRun)
                        Say("[试运行模式] 将删除 " + removed + " 行, 未修改 hosts。", ConsoleColor.Yellow);
                    else
                    {
                        Say("已删除 hosts 里的 Steam CDN 加速条目 (" + removed + " 行)。", ConsoleColor.Green);
                        if (!FlushDns(runCommand)) return Finish(4);
                        Say("恢复完成。建议重启 Steam。", ConsoleColor.Green);
                    }
                    return Finish(0);
                }

                Say("第 1 步 / 4  通过公共 DNS 解析 Steam 内容服务器域名 ...", ConsoleColor.Cyan);
                Dictionary<string, List<string>> names = ResolveAll();
                foreach (string h in CdnHosts)
                {
                    List<string> ips = names[h];
                    Say("   " + Pad(h, 26) + " -> " + ips.Count + " 个候选 IP" + (ips.Count == 0 ? "  (解析失败, 用备用种子)" : ""), ips.Count > 0 ? ConsoleColor.Gray : ConsoleColor.DarkYellow);
                }
                Console.WriteLine();

                Say("第 2 步 / 4  逐个实测哪些节点真的能连上并返回数据 ...", ConsoleColor.Cyan);
                List<Candidate> all = BuildCandidates(names);
                Say("   共 " + all.Count + " 个候选, 并发探测中 ...", ConsoleColor.Gray);
                ProbeAll(all);

                int live = all.Count(delegate (Candidate c) { return c.HttpOk; });
                Say("   探测完成: " + live + " / " + all.Count + " 个节点可用。", live > 0 ? ConsoleColor.Gray : ConsoleColor.Red);
                Console.WriteLine();

                List<string> lines = PickBest(all);
                PrintTable(all, lines);
                Console.WriteLine();

                if (lines.Count == 0)
                {
                    Say("没有节点通过 HTTP 探测, 未修改 hosts。请检查网络后重试。", ConsoleColor.Red);
                    return Finish(2);
                }

                Say("第 3 步 / 4  写入 hosts 文件 ...", ConsoleColor.Cyan);
                if (DryRun)
                {
                    Say("   [试运行模式] 不会真的修改 hosts。将要写入的内容:", ConsoleColor.Yellow);
                    foreach (string l in lines) Say("      " + l, ConsoleColor.Yellow);
                }
                else
                {
                    UpdateHosts(HostsPath(), DataDir, lines, false);
                    Say("   已写入 " + lines.Count + " 条记录", ConsoleColor.Green);
                    if (!FlushDns(runCommand)) return Finish(4);
                }
                Console.WriteLine();

                Say("第 4 步 / 4  重启 Steam ...", ConsoleColor.Cyan);
                string steamExe = FindSteam();
                if (steamExe == null)
                {
                    Say("   没找到 Steam 安装目录, 请手动关闭并重新打开 Steam。", ConsoleColor.Yellow);
                }
                else if (DryRun)
                {
                    Say("   [试运行模式] 跳过重启 Steam (" + steamExe + ")", ConsoleColor.Yellow);
                }
                else if (Ask("   找到 Steam: " + steamExe + "\r\n   现在自动重启 Steam 吗? (Y/N)"))
                {
                    RestartSteam(steamExe);
                }
                else
                {
                    Say("   已跳过。请手动重启 Steam 让设置生效。", ConsoleColor.Yellow);
                }

                Console.WriteLine();
                if (!DryRun)
                {
                    Say("完成! 请打开 Steam 验证下载。", ConsoleColor.Green);
                    Say("想撤销改动: 运行 SteamFix.exe --restore", ConsoleColor.DarkGray);
                }
                return Finish(0);
            }
            catch (Exception ex)
            {
                Console.WriteLine();
                Say("出错了: " + ex.Message, ConsoleColor.Red);
                Say(ex.ToString(), ConsoleColor.DarkGray);
                return Finish(1);
            }
        }

        private static int Finish(int code)
        {
            SaveLog();
            Pause();
            return code;
        }

        // ---------- 界面 ----------

        private static void Banner()
        {
            Console.WriteLine();
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("==========================================================");
            Console.WriteLine("   SteamFix v" + Ver + "   Steam 下载修复工具");
            Console.WriteLine("   解决「无法连接到内容服务器 / 下载卡住 / 速度 0 bps」");
            Console.WriteLine("==========================================================");
            Console.ResetColor();
            Console.WriteLine();
        }

        private static void Help()
        {
            Console.WriteLine("SteamFix v" + Ver + " - 修复 Steam 无法连接到内容服务器");
            Console.WriteLine();
            Console.WriteLine("  SteamFix.exe              探测可用 CDN 节点并写入 hosts (需要管理员)");
            Console.WriteLine("  SteamFix.exe --dry-run    只探测不修改 (看看有哪些节点可用)");
            Console.WriteLine("  SteamFix.exe --restore    删除本工具添加到 hosts 的内容");
            Console.WriteLine("  SteamFix.exe --restore --dry-run    仅预览要删除的行数");
            Console.WriteLine("  SteamFix.exe --nopause    结束后不等待按键");
            Console.WriteLine();
            Console.WriteLine("原理: Steam 下载时会把分片请求重定向到 CDN 节点, 但校园网/运营商");
            Console.WriteLine("      的 DNS 常常返回一大堆已失效的 IP, Steam 挨个超时后报错。");
            Console.WriteLine("      本工具用公共 DNS 拿到候选 IP, 逐个实测, 把真正可用的写进 hosts。");
        }

        private static void Say(string s, ConsoleColor c)
        {
            Console.ForegroundColor = c;
            Console.WriteLine(s);
            Console.ResetColor();
            Log.Add(s);
        }

        private static void Pause()
        {
            if (NoPause) return;
            try
            {
                if (Console.IsInputRedirected) return;
                Console.WriteLine();
                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.Write("按任意键退出 ...");
                Console.ResetColor();
                Console.ReadKey(true);
                Console.WriteLine();
            }
            catch { }
        }

        private static bool Ask(string q)
        {
            Console.ForegroundColor = ConsoleColor.White;
            Console.WriteLine(q);
            Console.ResetColor();
            try
            {
                if (Console.IsInputRedirected) return false;
                Console.Write("请输入 (Y/N): ");
                string s = Console.ReadLine();
                if (s == null) return false;
                s = s.Trim().ToLowerInvariant();
                return s == "y" || s == "yes" || s == "是";
            }
            catch { return false; }
        }

        private static string Pad(string s, int n)
        {
            if (s.Length >= n) return s;
            return s + new string(' ', n - s.Length);
        }

        // ---------- 管理员 ----------

        private static bool IsAdmin()
        {
            try
            {
                WindowsIdentity id = WindowsIdentity.GetCurrent();
                WindowsPrincipal p = new WindowsPrincipal(id);
                return p.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        private static int RunCommand(ProcessStartInfo info, int timeoutMs)
        {
            using (Process child = Process.Start(info))
            {
                if (child == null) throw new InvalidOperationException("未启动进程: " + info.FileName);
                if (!child.WaitForExit(timeoutMs))
                {
                    child.Kill();
                    throw new TimeoutException(info.FileName + " 超时。");
                }
                return child.ExitCode;
            }
        }

        private static int RunElevated(Func<ProcessStartInfo, int, int> runCommand)
        {
            Say("需要管理员权限来修改 hosts 文件, 正在申请提权 ...", ConsoleColor.Yellow);
            Say("请在弹窗里点『是』。", ConsoleColor.Yellow);
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = Assembly.GetExecutingAssembly().Location;
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.Arguments = (DoRestore ? "--restore " : "") + (NoPause ? "--nopause" : "");
                psi.WorkingDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return runCommand(psi, -1);
            }
            catch (Exception ex)
            {
                Say("提权被取消或失败: " + ex.Message, ConsoleColor.Red);
                Say("请右键 SteamFix.exe -> 以管理员身份运行。", ConsoleColor.Yellow);
                return Finish(3);
            }
        }

        // ---------- DNS ----------

        private static Dictionary<string, List<string>> ResolveAll()
        {
            Dictionary<string, List<string>> map = new Dictionary<string, List<string>>();
            foreach (string h in CdnHosts) map[h] = new List<string>();

            foreach (string server in DnsServers)
            {
                bool any = false;
                foreach (string h in CdnHosts)
                {
                    List<string> got = DnsQueryA(h, server, 3000);
                    if (got.Count > 0) any = true;
                    foreach (string ip in got) if (!map[h].Contains(ip)) map[h].Add(ip);
                }
                if (any && map.Values.All(delegate (List<string> v) { return v.Count > 0; })) break;
            }

            // 系统解析器补充
            foreach (string h in CdnHosts)
            {
                try
                {
                    IPAddress[] arr = Dns.GetHostAddresses(h);
                    foreach (IPAddress a in arr)
                        if (a.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string s = a.ToString();
                            if (!map[h].Contains(s)) map[h].Add(s);
                        }
                }
                catch { }
            }

            // 备用种子
            foreach (string pair in SeedPairs)
            {
                int eq = pair.IndexOf('=');
                string h = pair.Substring(0, eq);
                string[] ips = pair.Substring(eq + 1).Split(',');
                if (!map.ContainsKey(h)) continue;
                if (map[h].Count > 0) continue; // 只在解析失败时兜底
                foreach (string ip in ips) map[h].Add(ip.Trim());
            }

            return map;
        }

        private static byte[] BuildQuery(string domain)
        {
            List<byte> b = new List<byte>();
            int id = Math.Abs(Guid.NewGuid().GetHashCode()) % 65535;
            b.Add((byte)(id >> 8)); b.Add((byte)(id & 0xFF));
            b.Add(0x01); b.Add(0x00);
            b.Add(0x00); b.Add(0x01);
            b.Add(0x00); b.Add(0x00);
            b.Add(0x00); b.Add(0x00);
            b.Add(0x00); b.Add(0x00);
            foreach (string part in domain.Split('.'))
            {
                byte[] p = Encoding.ASCII.GetBytes(part);
                b.Add((byte)p.Length);
                b.AddRange(p);
            }
            b.Add(0x00);
            b.Add(0x00); b.Add(0x01);
            b.Add(0x00); b.Add(0x01);
            return b.ToArray();
        }

        private static int SkipName(byte[] buf, int pos)
        {
            while (pos < buf.Length)
            {
                byte len = buf[pos];
                if (len == 0) return pos + 1;
                if ((len & 0xC0) == 0xC0) return pos + 2;
                pos += 1 + len;
            }
            return pos;
        }

        private static List<string> ParseAnswers(byte[] buf)
        {
            List<string> res = new List<string>();
            if (buf == null || buf.Length < 12) return res;
            int qd = (buf[4] << 8) | buf[5];
            int an = (buf[6] << 8) | buf[7];
            int pos = 12;
            for (int i = 0; i < qd; i++)
            {
                pos = SkipName(buf, pos) + 4;
                if (pos > buf.Length) return res;
            }
            for (int i = 0; i < an; i++)
            {
                if (pos >= buf.Length) break;
                pos = SkipName(buf, pos);
                if (pos + 10 > buf.Length) break;
                int type = (buf[pos] << 8) | buf[pos + 1];
                int rdlen = (buf[pos + 8] << 8) | buf[pos + 9];
                pos += 10;
                if (pos + rdlen > buf.Length) break;
                if (type == 1 && rdlen == 4)
                    res.Add(buf[pos] + "." + buf[pos + 1] + "." + buf[pos + 2] + "." + buf[pos + 3]);
                pos += rdlen;
            }
            return res;
        }

        private static List<string> DnsQueryA(string domain, string server, int timeoutMs)
        {
            List<string> res = new List<string>();
            UdpClient udp = null;
            try
            {
                udp = new UdpClient();
                udp.Client.ReceiveTimeout = timeoutMs;
                udp.Connect(server, 53);
                byte[] q = BuildQuery(domain);
                udp.Send(q, q.Length);
                IPEndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                byte[] resp = udp.Receive(ref ep);
                res = ParseAnswers(resp);
            }
            catch { }
            finally { if (udp != null) { try { udp.Close(); } catch { } } }
            return res;
        }

        // ---------- 探测 ----------

        private static List<Candidate> BuildCandidates(Dictionary<string, List<string>> names)
        {
            List<Candidate> all = new List<Candidate>();
            foreach (string h in CdnHosts)
            {
                List<string> ips = names[h];
                int n = 0;
                foreach (string ip in ips)
                {
                    if (n++ >= MaxIPsPerHost) break;
                    Candidate c = new Candidate();
                    c.Host = h;
                    c.IP = ip;
                    all.Add(c);
                }
            }
            return all;
        }

        private static void ProbeAll(List<Candidate> all)
        {
            List<Task> tasks = new List<Task>();
            foreach (Candidate c in all)
            {
                Candidate local = c;
                tasks.Add(Task.Factory.StartNew(delegate { Probe(local); }));
            }
            if (!Task.WaitAll(tasks.ToArray(), 90000))
                throw new TimeoutException("节点探测超时, 未修改 hosts。");
        }

        private static void Probe(Candidate c)
        {
            TcpClient tcp = new TcpClient();
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                IAsyncResult ar = tcp.BeginConnect(c.IP, 80, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(ConnectTimeoutMs, false))
                {
                    try { tcp.Close(); } catch { }
                    return;
                }
                tcp.EndConnect(ar);
                c.TcpOk = true;

                NetworkStream ns = tcp.GetStream();
                ns.ReadTimeout = ReadTimeoutMs;
                ns.WriteTimeout = ReadTimeoutMs;
                string req = "GET / HTTP/1.1\r\nHost: " + c.Host + "\r\nUser-Agent: SteamFix/" + Ver + "\r\nAccept: */*\r\nConnection: close\r\n\r\n";
                byte[] rb = Encoding.ASCII.GetBytes(req);
                ns.Write(rb, 0, rb.Length);
                ns.Flush();

                c.HttpStatus = ReadHttpStatus(ns);
            }
            catch (IOException) { }
            catch (SocketException) { }
            finally
            {
                c.ResponseMs = (int)sw.ElapsedMilliseconds;
                tcp.Close();
            }
        }

        // TCP 可能拆分响应头。限制总读取时间和头部大小, 不下载正文。
        internal static int ReadHttpStatus(Stream stream)
        {
            Stopwatch timer = Stopwatch.StartNew();
            byte[] buf = new byte[16384];
            int used = 0;
            while (used < buf.Length)
            {
                int remaining = ReadTimeoutMs - (int)timer.ElapsedMilliseconds;
                if (remaining <= 0) return 0;
                if (stream.CanTimeout) stream.ReadTimeout = remaining;
                int n = stream.Read(buf, used, buf.Length - used);
                if (n == 0) return 0;
                int start = Math.Max(3, used);
                used += n;
                for (int i = start; i < used; i++)
                {
                    if (buf[i - 3] != 13 || buf[i - 2] != 10 || buf[i - 1] != 13 || buf[i] != 10) continue;
                    string[] header = Encoding.ASCII.GetString(buf, 0, i - 3)
                        .Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    Match status = Regex.Match(header[0], @"\AHTTP/1\.[01] ([1-5][0-9]{2})(?: [^\r\n]*)?\z");
                    if (!status.Success) return 0;
                    int code = int.Parse(status.Groups[1].Value);
                    bool location = false;
                    for (int j = 1; j < header.Length; j++)
                    {
                        int colon = header[j].IndexOf(':');
                        if (colon < 1 || !Regex.IsMatch(header[j], @"\A[!#$%&'*+.^_|~0-9A-Za-z-]+:[^\r\n]*\z")) return 0;
                        if (header[j].StartsWith("Location:", StringComparison.OrdinalIgnoreCase)
                            && header[j].Substring(colon + 1).Trim().Length > 0) location = true;
                    }
                    if (code >= 300 && code < 400 && !location) return 0;
                    return code;
                }
            }
            return 0;
        }

        internal static List<string> PickBest(List<Candidate> all)
        {
            List<string> lines = new List<string>();
            foreach (string h in CdnHosts)
            {
                string host = h;
                List<Candidate> grp = all.Where(delegate (Candidate c) { return c.Host == host && c.HttpOk; }).ToList();
                grp = grp.OrderBy(delegate (Candidate c) { return c.ResponseMs; }).Take(KeepPerHost).ToList();
                foreach (Candidate c in grp)
                    lines.Add(Pad(c.IP, 17) + c.Host);
            }
            return lines;
        }

        private static void PrintTable(List<Candidate> all, List<string> chosen)
        {
            Say("   实测结果 (只列能连上的):", ConsoleColor.Cyan);
            List<Candidate> ok = all.Where(delegate (Candidate c) { return c.TcpOk; })
                                   .OrderBy(delegate (Candidate c) { return c.Host; })
                                   .ThenByDescending(delegate (Candidate c) { return c.HttpOk; })
                                   .ThenBy(delegate (Candidate c) { return c.ResponseMs; })
                                   .ToList();
            if (ok.Count == 0) { Say("     (无)", ConsoleColor.Red); return; }

            HashSet<string> chosenSet = new HashSet<string>();
            foreach (string l in chosen) chosenSet.Add(l);

            foreach (Candidate c in ok)
            {
                bool sel = chosenSet.Contains(Pad(c.IP, 17) + c.Host);
                string state = c.HttpStatus == 0 ? "HTTP 无效或超时" : "HTTP " + c.HttpStatus + (c.HttpOk ? " 正常" : " 未通过");
                string row = "     " + (sel ? "[采用] " : "       ") + Pad(c.Host, 26) + Pad(c.IP, 17)
                    + Pad(c.ResponseMs + "ms", 9) + state;
                Console.ForegroundColor = sel ? ConsoleColor.Green : (c.HttpOk ? ConsoleColor.Gray : ConsoleColor.DarkGray);
                Console.WriteLine(row);
                Console.ResetColor();
                Log.Add(row);
            }
        }

        // ---------- hosts ----------

        private static string HostsPath()
        {
            if (HostsFileOverride != null) return HostsFileOverride;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers\\etc\\hosts");
        }

        // 只删除完整配对的标记块。保留其余各行原有的换行符和末尾空白。
        private static string StripBlock(string text, out int removed)
        {
            string[] parts = Regex.Split(text, @"(\r\n|\r|\n)");
            StringBuilder kept = new StringBuilder(text.Length);
            bool inside = false;
            removed = 0;
            for (int i = 0; i < parts.Length; i += 2)
            {
                string line = parts[i].Trim(' ', '\t');
                if (line == BeginMark)
                {
                    if (inside) throw new InvalidDataException("hosts 中的 SteamFix 开始标记重复。");
                    inside = true;
                }
                if (line == EndMark && !inside)
                    throw new InvalidDataException("hosts 中的 SteamFix 结束标记缺少开始标记。");
                if (inside)
                {
                    removed++;
                    if (line == EndMark) inside = false;
                }
                else
                {
                    kept.Append(parts[i]);
                    if (i + 1 < parts.Length) kept.Append(parts[i + 1]);
                }
            }
            if (inside) throw new InvalidDataException("hosts 中的 SteamFix 标记不完整, 请检查结束标记。");
            return kept.ToString();
        }

        // 新增内容全是 ASCII。对无 BOM 的 UTF-8、GBK 等按字节一一映射,
        // 不猜测代码页, 避免解码再编码时损坏原文件的非 ASCII 字节。
        private static Encoding HostsEncoding(byte[] raw)
        {
            if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE)
                return new UnicodeEncoding(false, true, true);
            if (raw.Length >= 2 && raw[0] == 0xFE && raw[1] == 0xFF)
                return new UnicodeEncoding(true, true, true);
            if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                return new UTF8Encoding(true, true);
            return Encoding.GetEncoding(28591);
        }

        // lines 为 null 表示恢复。先校验文件, 确认需要写入后再备份并原子替换。
        internal static int UpdateHosts(string path, string backupDir, List<string> lines, bool preview)
        {
            path = Path.GetFullPath(path);
            byte[] original = File.ReadAllBytes(path);
            Encoding enc = HostsEncoding(original);
            int offset = enc.GetPreamble().Length;
            string text = enc.GetString(original, offset, original.Length - offset);
            if (text.IndexOf('\0') >= 0)
                throw new InvalidDataException("无法识别 hosts 编码, 未修改文件。");
            int removed;
            string result = StripBlock(text, out removed);
            if (preview || (lines == null && removed == 0)) return removed;

            if (lines != null)
            {
                if (lines.Count == 0) throw new ArgumentException("没有可用的 hosts 条目。");
                Match match = Regex.Match(result, @"\r\n|\r|\n");
                string nl = match.Success ? match.Value : Environment.NewLine;
                // 放在文件开头, 使原文件即使没有结尾换行也能逐字节恢复。
                result = BeginMark + nl
                    + "# Generated by SteamFix v" + Ver + " at " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + nl
                    + "# SteamFix.exe --restore   removes this block." + nl
                    + string.Join(nl, lines) + nl + EndMark + nl + result;
            }

            Directory.CreateDirectory(backupDir);
            string backup = Path.Combine(backupDir, "hosts.bak_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N"));
            using (FileStream file = new FileStream(backup, FileMode.CreateNew, FileAccess.Write))
                file.Write(original, 0, original.Length);
            Say("   已备份原 hosts -> " + backup, ConsoleColor.Gray);

            string temp = Path.Combine(Path.GetDirectoryName(path), Path.GetRandomFileName());
            bool created = false;
            try
            {
                using (FileStream file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                {
                    created = true;
                    byte[] bytes = enc.GetBytes(result);
                    file.Write(original, 0, offset);
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }
                if (!original.SequenceEqual(File.ReadAllBytes(path)))
                    throw new IOException("hosts 已被其他程序修改, 请重试。");
                FileAttributes attrs = File.GetAttributes(path);
                try
                {
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                    File.Replace(temp, path, null);
                }
                finally
                {
                    if (File.Exists(path) && File.GetAttributes(path) != attrs)
                        File.SetAttributes(path, attrs);
                }
            }
            finally
            {
                if (created && File.Exists(temp)) File.Delete(temp);
            }
            return removed;
        }

        private static bool FlushDns(Func<ProcessStartInfo, int, int> runCommand)
        {
            try
            {
                string ipconfig = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
                ProcessStartInfo psi = new ProcessStartInfo(ipconfig, "/flushdns");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                int code = runCommand(psi, 10000);
                if (code != 0) throw new IOException("ipconfig 退出码 " + code);
                Say("   已刷新 DNS 缓存", ConsoleColor.Gray);
                return true;
            }
            catch (Exception ex)
            {
                Say("hosts 已修改, 但刷新 DNS 失败: " + ex.Message + " 请以管理员身份运行 ipconfig /flushdns。", ConsoleColor.Yellow);
                return false;
            }
        }

        // ---------- Steam ----------

        private static string FindSteam()
        {
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                    if (k != null) { object v = k.GetValue("SteamPath"); if (v != null) { string s = Path.Combine(v.ToString().Replace('/', '\\'), "steam.exe"); if (File.Exists(s)) return s; } }
            }
            catch { }
            try
            {
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam"))
                    if (k != null) { object v = k.GetValue("InstallPath"); if (v != null) { string s = Path.Combine(v.ToString().Replace('/', '\\'), "steam.exe"); if (File.Exists(s)) return s; } }
            }
            catch { }
            string[] guess = new string[]
            {
                @"C:\Program Files (x86)\Steam\steam.exe",
                @"C:\Program Files\Steam\steam.exe",
                @"D:\Steam\steam.exe",
                @"E:\Steam\steam.exe"
            };
            foreach (string g in guess) if (File.Exists(g)) return g;
            return null;
        }

        private static void RestartSteam(string steamExe)
        {
            try
            {
                Process[] ps = Process.GetProcessesByName("steam");
                if (ps.Length > 0)
                {
                    Say("   正在关闭 Steam ...", ConsoleColor.Gray);
                    ProcessStartInfo si = new ProcessStartInfo(steamExe, "-shutdown");
                    si.UseShellExecute = false;
                    try { Process.Start(si); } catch { }
                    for (int i = 0; i < 40; i++)
                    {
                        System.Threading.Thread.Sleep(1500);
                        if (Process.GetProcessesByName("steam").Length == 0) break;
                    }
                }
                Say("   正在启动 Steam ...", ConsoleColor.Gray);
                ProcessStartInfo st = new ProcessStartInfo(steamExe);
                st.UseShellExecute = true;
                st.WorkingDirectory = Path.GetDirectoryName(steamExe);
                Process.Start(st);
                Say("   Steam 已重启。", ConsoleColor.Green);
            }
            catch (Exception ex)
            {
                Say("   自动重启失败 (" + ex.Message + "), 请手动重启 Steam。", ConsoleColor.Yellow);
            }
        }

        // ---------- 日志 ----------

        private static void SaveLog()
        {
            if (DryRun) return;
            try
            {
                Directory.CreateDirectory(DataDir);
                string p = Path.Combine(DataDir, "steamfix.log");
                List<string> sb = new List<string>();
                sb.Add("========== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " SteamFix v" + Ver + " ==========");
                sb.AddRange(Log);
                sb.Add("");
                File.AppendAllLines(p, sb.ToArray(), new UTF8Encoding(true));
            }
            catch { }
        }
    }
}
