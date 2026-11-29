using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace LocalRelay
{
    /// <summary>
    /// 命令行入口示例：
    ///   LocalRelay.exe --config relay.ini
    ///   LocalRelay.exe --listen 8877 --upstream 1.2.3.4:8080 --user u --pass p
    ///
    /// 不传 --user/--pass 就当作上游不需要认证。
    /// </summary>
    public class Program
    {
        public static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            Dictionary<string, string> kv = ParseArgs(args);
            string configPath = kv.ContainsKey("config") ? kv["config"] : "relay.ini";

            RelayOptions opt = new RelayOptions();

            if (File.Exists(configPath))
            {
                Dictionary<string, string> ini = ParseIni(configPath);
                if (ini.ContainsKey("listen_address")) opt.ListenAddress = ini["listen_address"];
                if (ini.ContainsKey("listen_port")) opt.ListenPort = int.Parse(ini["listen_port"]);
                if (ini.ContainsKey("upstream_host")) opt.UpstreamHost = ini["upstream_host"];
                if (ini.ContainsKey("upstream_port")) opt.UpstreamPort = int.Parse(ini["upstream_port"]);
                if (ini.ContainsKey("upstream_user")) opt.UpstreamUser = ini["upstream_user"];
                if (ini.ContainsKey("upstream_pass")) opt.UpstreamPass = ini["upstream_pass"];
                if (ini.ContainsKey("max_connections")) opt.MaxConnections = int.Parse(ini["max_connections"]);
                if (ini.ContainsKey("connect_timeout_ms")) opt.ConnectTimeoutMs = int.Parse(ini["connect_timeout_ms"]);
                if (ini.ContainsKey("enable_pac")) opt.EnablePac = ini["enable_pac"] == "1";
                if (ini.ContainsKey("pac_domains"))
                {
                    string[] parts = ini["pac_domains"].Split(',');
                    List<string> list = new List<string>();
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string s = parts[i].Trim();
                        if (s.Length > 0) list.Add(s);
                    }
                    opt.PacDomains = list.ToArray();
                }
                Console.WriteLine("已读取配置 " + Path.GetFullPath(configPath));
            }

            // 命令行覆盖配置文件
            if (kv.ContainsKey("listen"))
            {
                string[] lp = kv["listen"].Split(':');
                if (lp.Length == 2)
                {
                    opt.ListenAddress = lp[0];
                    opt.ListenPort = int.Parse(lp[1]);
                }
                else
                {
                    opt.ListenPort = int.Parse(lp[0]);
                }
            }
            if (kv.ContainsKey("upstream"))
            {
                string[] up = kv["upstream"].Split(':');
                opt.UpstreamHost = up[0];
                opt.UpstreamPort = int.Parse(up[1]);
            }
            if (kv.ContainsKey("user")) opt.UpstreamUser = kv["user"];
            if (kv.ContainsKey("pass")) opt.UpstreamPass = kv["pass"];

            RelayCore core = new RelayCore();
            core.Options = opt;
            core.Log = delegate(string s)
            {
                Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s);
            };

            if (!core.Start())
            {
                Console.WriteLine("启动失败，按回车退出");
                Console.ReadLine();
                return 1;
            }

            Console.WriteLine();
            Console.WriteLine("用法举例：把这个端口填到需要走代理的程序里");
            Console.WriteLine("  http://" + opt.ListenAddress + ":" + opt.ListenPort);
            Console.WriteLine("按回车停止。");
            Console.ReadLine();

            core.Stop();
            return 0;
        }

        static Dictionary<string, string> ParseArgs(string[] args)
        {
            Dictionary<string, string> kv = new Dictionary<string, string>();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("--")) continue;
                string key = a.Substring(2);
                string val = "";
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    val = args[i + 1];
                    i++;
                }
                kv[key.ToLower()] = val;
            }
            return kv;
        }

        // 极简 ini：key=value，# 开头是注释
        static Dictionary<string, string> ParseIni(string path)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim().ToLower();
                string v = line.Substring(eq + 1).Trim();
                d[k] = v;
            }
            return d;
        }
    }
}
