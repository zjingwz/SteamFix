using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace SteamFix
{
    internal static class SteamFixTests
    {
        const string Begin = "# === SteamFix BEGIN (Steam CDN hosts) ===";
        const string End = "# === SteamFix END ===";
        const string Host = "dl.steam.clngaa.com";
        const string Other = "192.0.2.10 printer.local";
        static readonly List<string> Lines = new List<string> { "192.0.2.1 " + Host };
        static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SteamFixTests-" + Guid.NewGuid().ToString("N"));
        static readonly string Hosts = Path.Combine(Root, "test hosts");
        static readonly string Data = Path.Combine(Root, "data");
        static int checks;

        static void Check(bool ok, string name)
        {
            if (!ok) throw new Exception("FAILED: " + name);
            checks++;
        }

        sealed class FragmentedStream : MemoryStream
        {
            public FragmentedStream(string reply) : base(Encoding.ASCII.GetBytes(reply)) { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                return base.Read(buffer, offset, Math.Min(count, 3));
            }
        }

        static Candidate Probe(string response)
        {
            using (Stream stream = new FragmentedStream(response))
                return new Candidate { Host = Host, IP = "192.0.2.1", TcpOk = true,
                    HttpStatus = Program.ReadHttpStatus(stream) };
        }

        static void TestHttp()
        {
            Check(Probe("HTTP/1.1 200 OK\r\n\r\n").HttpOk, "fragmented 200");
            Check(Probe("HTTP/1.0 302 Found\r\nlocation: /content\r\n\r\n").HttpOk, "302 Location");
            var rejected = new List<Candidate>();
            foreach (string response in new[] { "garbage\r\n\r\n", "HTTP/1.1 200 OK\r\n",
                "HTTP/1.1 503 Unavailable\r\n\r\n", "HTTP/1.1 403 Forbidden\r\n\r\n",
                "HTTP/1.1 302 Found\r\n\r\n", "HTTP/1.1 200 OK\r\nbad header\r\n\r\n",
                "HTTP/1.1 200X\r\n\r\n", "HTTP/1.1 200 OK\r\nX: " + new string('x', 16384) + "\r\n\r\n" })
            {
                Candidate c = Probe(response);
                Check(!c.HttpOk, "reject " + response.Substring(0, Math.Min(24, response.Length)));
                rejected.Add(c);
            }
            rejected.Add(new Candidate { Host = Host, IP = "192.0.2.2", TcpOk = true }); // 读取超时
            Check(Program.PickBest(rejected).Count == 0, "no TCP fallback");
            foreach (int ms in new[] { 90, 10, 20 })
                rejected.Add(new Candidate { Host = Host, IP = "192.0.2." + ms, TcpOk = true, HttpStatus = 200, ResponseMs = ms });
            var picked = Program.PickBest(rejected);
            Check(picked.Count == 2 && picked[0].StartsWith("192.0.2.10 ") && picked[1].StartsWith("192.0.2.20 "), "rank by HTTP time");
        }

        static string[] Backups()
        {
            return Directory.Exists(Data) ? Directory.GetFiles(Data, "hosts.bak_*") : new string[0];
        }

        static void TestMarkers()
        {
            foreach (string bad in new[] { Begin + "\n" + Other, End, Begin + "\n" + Begin + "\n" + End,
                Begin + "\n" + End + "\n" + End })
            {
                File.WriteAllText(Hosts, bad);
                foreach (var entries in new[] { Lines, null })
                {
                    bool failed = false;
                    try { Program.UpdateHosts(Hosts, Data, entries, false); }
                    catch (InvalidDataException) { failed = true; }
                    Check(failed && File.ReadAllText(Hosts) == bad && Backups().Length == 0, "reject mismatched markers");
                }
            }
            File.WriteAllText(Hosts, Other);
            File.SetAttributes(Hosts, FileAttributes.ReadOnly);
            DateTime stamp = File.GetLastWriteTimeUtc(Hosts);
            Check(Program.UpdateHosts(Hosts, Data, null, false) == 0, "nothing to restore");
            Check(File.GetLastWriteTimeUtc(Hosts) == stamp && File.ReadAllText(Hosts) == Other
                && File.GetAttributes(Hosts) == FileAttributes.ReadOnly && Backups().Length == 0, "no-op keeps metadata");
            File.SetAttributes(Hosts, FileAttributes.Normal);
            bool failedBackup = false;
            try { Program.UpdateHosts(Hosts, Hosts, Lines, false); }
            catch (IOException) { failedBackup = true; }
            Check(failedBackup && File.ReadAllText(Hosts) == Other, "failed backup leaves hosts unchanged");
        }

        static void TestEncoding(Encoding enc)
        {
            string label = enc.WebName + " BOM=" + enc.GetPreamble().Length;
            File.WriteAllText(Hosts, "# 测试用\r\n127.0.0.1 localhost\n\n" + Other, enc);
            File.SetAttributes(Hosts, FileAttributes.ReadOnly | FileAttributes.Hidden);
            FileAttributes attrs = File.GetAttributes(Hosts);
            byte[] original = File.ReadAllBytes(Hosts);
            string[] before = Backups();
            Program.UpdateHosts(Hosts, Data, Lines, false);
            Check(File.GetAttributes(Hosts) == attrs && File.ReadAllText(Hosts, enc).Contains(Lines[0]), "write " + label);
            Check(original.SequenceEqual(File.ReadAllBytes(Backups().Except(before).Single())), "write backup " + label);
            Check(Program.UpdateHosts(Hosts, Data, Lines, false) == 5, "replace prior block " + label);
            byte[] updated = File.ReadAllBytes(Hosts);
            before = Backups();
            Check(Program.UpdateHosts(Hosts, Data, null, false) == 5, "restore one block " + label);
            Check(updated.SequenceEqual(File.ReadAllBytes(Backups().Except(before).Single())), "restore backup " + label);
            Check(original.SequenceEqual(File.ReadAllBytes(Hosts)) && File.GetAttributes(Hosts) == attrs, "exact roundtrip " + label);
            File.SetAttributes(Hosts, FileAttributes.Normal);
        }

        static void TestCommands()
        {
            string block = Begin + "\n" + Lines[0] + "\n" + End + "\n";
            string[] restore = { "--restore", "--nopause", "--hosts-file=" + Hosts };
            string[] admin = { "--restore", "--nopause" };
            Func<bool> unprivileged = delegate { return false; };
            int calls = 0;
            Func<ProcessStartInfo, int, int> success = delegate(ProcessStartInfo info, int timeout)
            {
                calls++;
                Check(Path.GetFileName(info.FileName) == "ipconfig.exe" && info.Arguments == "/flushdns" && timeout == 10000, "flush command");
                return 0;
            };
            File.WriteAllText(Hosts, block + Other);
            int count = Backups().Length;
            int result = Program.Run(restore.Concat(new[] { "-n" }).ToArray(), Data, unprivileged, success);
            Check(result == 0 && calls == 0 && File.ReadAllText(Hosts) == block + Other
                && Backups().Length == count && !File.Exists(Path.Combine(Data, "steamfix.log")), "dry restore has no side effects");
            Check(Program.Run(restore, Data, unprivileged, success) == 0 && calls == 1 && File.ReadAllText(Hosts) == Other, "restore flush");
            Check(Program.Run(restore, Data, unprivileged, success) == 0 && calls == 1, "skip flush on no-op");
            File.Delete(Hosts);
            Check(Program.Run(restore, Data, unprivileged, success) == 1 && calls == 1, "missing hosts handled");
            Check(Program.Run(admin, Data, unprivileged, delegate { throw new System.ComponentModel.Win32Exception(1223); }) == 3, "UAC cancelled");
            Check(Program.Run(admin, Data, unprivileged, delegate(ProcessStartInfo info, int timeout)
            {
                return info.Verb == "runas" && info.Arguments == "--restore --nopause" && timeout == -1 ? 2 : 0;
            }) == 2, "propagate child exit code");
            File.WriteAllText(Hosts, block + Other);
            string log = Path.Combine(Data, "steamfix.log");
            int offset = File.ReadAllText(log).Length;
            Check(Program.Run(restore, Data, unprivileged, delegate { return 1; }) == 4 && File.ReadAllText(Hosts) == Other, "flush nonzero");
            string last = File.ReadAllText(log).Substring(offset);
            Check(last.Contains("刷新 DNS 失败") && !last.Contains("已刷新 DNS 缓存") && !last.Contains("恢复完成"), "no false DNS success");
            File.WriteAllText(Hosts, block + Other);
            Check(Program.Run(restore, Data, unprivileged, delegate { throw new TimeoutException(); }) == 4, "flush timeout");
            File.WriteAllText(Hosts, Begin + "\n" + Other);
            Check(Program.Run(restore, Data, unprivileged, success) == 1 && calls == 1 && File.ReadAllText(Hosts).Contains(Other), "abort damaged restore");
        }

        static int Main()
        {
            Directory.CreateDirectory(Root);
            TextWriter output = Console.Out;
            try
            {
                Console.SetOut(TextWriter.Null);
                TestHttp();
                TestMarkers();
                foreach (Encoding enc in new Encoding[] { new UTF8Encoding(false), new UTF8Encoding(true),
                    Encoding.GetEncoding(936), Encoding.Unicode, Encoding.BigEndianUnicode })
                    TestEncoding(enc);
                TestCommands();
                output.WriteLine("PASS: " + checks + " checks");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
            finally
            {
                Console.SetOut(output);
                if (File.Exists(Hosts)) File.SetAttributes(Hosts, FileAttributes.Normal);
                Directory.Delete(Root, true);
            }
        }
    }
}
