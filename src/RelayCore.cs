using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace LocalRelay
{
    /// <summary>
    /// 中继配置。所有字段都可以从配置文件或代码传入，内核不内置任何地址与凭据。
    /// </summary>
    public class RelayOptions
    {
        public string ListenAddress = "127.0.0.1";
        public int ListenPort = 8877;
        public string UpstreamHost = "";
        public int UpstreamPort = 0;
        public string UpstreamUser = "";
        public string UpstreamPass = "";

        // 并发上限，超过就返回 503，保护本机与上游
        public int MaxConnections = 64;
        // 建立上游连接的超时（毫秒）。注意：这只是建连超时，不是读超时
        public int ConnectTimeoutMs = 8000;
        // 是否响应 /proxy.pac 请求
        public bool EnablePac = true;
        // PAC 里要走的域名后缀，留空则 PAC 全部 DIRECT
        public string[] PacDomains = new string[0];

        public bool UpstreamHasAuth()
        {
            return !string.IsNullOrEmpty(UpstreamUser);
        }
    }

    /// <summary>
    /// 本地转发中继：在本机监听一个端口，把进来的 HTTP 请求和 HTTPS CONNECT 隧道
    /// 转交给一个上游 HTTP 代理（可带上游 Basic 认证）。
    ///
    /// 设计要点：
    ///  - 隧道内是加密流，代理只做透传，不做任何解密，也看不到内容
    ///  - 读超时必须为 0。流式响应（SSE、逐字输出）经常长时间没有数据，
    ///    一旦设置了读超时就会被误判成断线，表现为 unexpected EOF
    ///  - 关掉 Nagle 让交互小包立刻发出
    /// </summary>
    public class RelayCore
    {
        public RelayOptions Options = new RelayOptions();

        /// <summary>日志回调，可替换成 UI 回调或控制台输出</summary>
        public Action<string> Log = delegate { };

        public bool IsRunning { get { return running; } }
        public string LastError = "";

        volatile bool running = false;
        Socket listener;
        string authHeader;
        int activeCount;
        long errStamp;

        public bool Start()
        {
            if (Options.UpstreamHost.Length == 0 || Options.UpstreamPort <= 0)
            {
                Log("上游地址或端口没填，无法启动");
                return false;
            }
            if (Options.ListenPort < 1 || Options.ListenPort > 65535)
            {
                Log("本地端口 " + Options.ListenPort + " 不合法（1 到 65535）");
                return false;
            }

            if (Options.UpstreamHasAuth())
            {
                string raw = Options.UpstreamUser + ":" + Options.UpstreamPass;
                authHeader = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            }

            // 1) 正常绑定
            bool ok = TryBind(false);
            // 2) 半秒后重试，等上一个实例把端口释放干净
            if (!ok) { Thread.Sleep(500); ok = TryBind(false); }
            // 3) 端口仍被占用时强制复用（程序被强杀后常见）
            bool reused = false;
            if (!ok) { ok = TryBind(true); reused = ok; }
            if (!ok)
            {
                Log("启动失败：" + LastError);
                return false;
            }

            Log("已启动  " + Options.ListenAddress + ":" + Options.ListenPort
                + "  ->  " + Options.UpstreamHost + ":" + Options.UpstreamPort
                + (reused ? "（端口复用）" : ""));
            return true;
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Close(); } catch { }
            Log("已停止");
        }

        bool TryBind(bool reuse)
        {
            try
            {
                Socket s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                if (reuse) s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                s.Bind(new IPEndPoint(IPAddress.Parse(Options.ListenAddress), Options.ListenPort));
                s.Listen(500);
                listener = s;
                running = true;
                Thread t = new Thread(AcceptLoop);
                t.IsBackground = true;
                t.Start();
                return true;
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                return false;
            }
        }

        void AcceptLoop()
        {
            while (running)
            {
                TcpClient client = null;
                try
                {
                    Socket sc = listener.Accept();
                    client = new TcpClient();
                    client.Client = sc;
                }
                catch { break; }

                if (!running) { try { client.Close(); } catch { } break; }

                if (Interlocked.Increment(ref activeCount) > Options.MaxConnections)
                {
                    Interlocked.Decrement(ref activeCount);
                    try
                    {
                        WriteSimple(client.GetStream(), "HTTP/1.1 503 Busy\r\nContent-Length: 0\r\n\r\n");
                        client.Close();
                    }
                    catch { }
                    continue;
                }

                ThreadPool.QueueUserWorkItem(delegate(object o)
                {
                    TcpClient c = (TcpClient)o;
                    try { Handle(c); }
                    catch { }
                    finally
                    {
                        try { c.Close(); } catch { }
                        Interlocked.Decrement(ref activeCount);
                    }
                }, client);
            }
        }

        void Handle(TcpClient client)
        {
            // 读超时 0 = 无限等待。流式响应不能有读超时
            client.NoDelay = true;
            client.ReceiveBufferSize = 262144;
            client.SendBufferSize = 262144;
            client.ReceiveTimeout = 0;
            client.SendTimeout = 30000;

            NetworkStream cs = client.GetStream();
            string first = ReadLine(cs);
            if (first == null) return;

            string[] parts = first.Split(' ');
            if (parts.Length < 2) return;

            string method = parts[0].ToUpper();
            string target = parts[1];

            if (Options.EnablePac && method == "GET"
                && target.IndexOf("/proxy.pac", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                ServePac(cs);
                return;
            }

            if (method == "CONNECT")
            {
                DoConnect(cs, target);
                return;
            }

            DoHttp(cs, method, target);
        }

        void ServePac(NetworkStream cs)
        {
            string pac = BuildPac("PROXY " + LocalIp() + ":" + Options.ListenPort);
            byte[] body = Encoding.UTF8.GetBytes(pac);
            StringBuilder sb = new StringBuilder();
            sb.Append("HTTP/1.1 200 OK\r\n");
            sb.Append("Content-Type: application/x-ns-proxy-autoconfig\r\n");
            sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] head = Encoding.UTF8.GetBytes(sb.ToString());
            cs.Write(head, 0, head.Length);
            cs.Write(body, 0, body.Length);
            cs.Flush();
            DrainHeaders(cs);
        }

        void DoConnect(NetworkStream cs, string target)
        {
            DrainHeaders(cs);

            string host = target;
            int port = 443;
            int idx = target.LastIndexOf(':');
            if (idx > 0)
            {
                host = target.Substring(0, idx);
                int.TryParse(target.Substring(idx + 1), out port);
            }

            TcpClient up = ConnectUpstream();
            if (up == null)
            {
                ErrLog("连不上上游 " + Options.UpstreamHost + ":" + Options.UpstreamPort);
                WriteSimple(cs, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                return;
            }

            try
            {
                NetworkStream us = up.GetStream();
                StringBuilder sb = new StringBuilder();
                sb.Append("CONNECT ").Append(host).Append(':').Append(port).Append(" HTTP/1.1\r\n");
                sb.Append("Host: ").Append(host).Append(':').Append(port).Append("\r\n");
                if (authHeader != null)
                    sb.Append("Proxy-Authorization: ").Append(authHeader).Append("\r\n");
                sb.Append("\r\n");

                byte[] req = Encoding.ASCII.GetBytes(sb.ToString());
                us.Write(req, 0, req.Length);
                us.Flush();

                string status = ReadLine(us);
                if (status == null)
                {
                    WriteSimple(cs, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                    return;
                }
                DrainHeaders(us);

                if (status.IndexOf(" 200") < 0)
                {
                    if (status.IndexOf("407") >= 0) ErrLog("上游认证失败（407）");
                    else if (status.IndexOf("429") >= 0) ErrLog("上游限速（429）");
                    else ErrLog("上游拒绝连接：" + status.Trim());
                    WriteSimple(cs, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                    return;
                }

                WriteSimple(cs, "HTTP/1.1 200 Connection Established\r\n\r\n");
                PipeBoth(cs, us);
            }
            catch { }
            finally { try { up.Close(); } catch { } }
        }

        void DoHttp(NetworkStream cs, string method, string target)
        {
            List<string> headers = new List<string>();
            string line;
            while ((line = ReadLine(cs)) != null && line.Length > 0)
            {
                string lower = line.ToLower();
                if (lower.StartsWith("proxy-connection:")) continue;
                if (lower.StartsWith("proxy-authorization:")) continue;
                if (lower.StartsWith("connection:")) continue;
                headers.Add(line);
            }

            if (target.StartsWith("/")) target = "http://" + headers[0];

            TcpClient up = ConnectUpstream();
            if (up == null)
            {
                ErrLog("连不上上游 " + Options.UpstreamHost + ":" + Options.UpstreamPort);
                WriteSimple(cs, "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
                return;
            }

            try
            {
                NetworkStream us = up.GetStream();
                StringBuilder sb = new StringBuilder();
                sb.Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n");
                for (int i = 0; i < headers.Count; i++) sb.Append(headers[i]).Append("\r\n");
                sb.Append("Connection: close\r\n");
                if (authHeader != null)
                    sb.Append("Proxy-Authorization: ").Append(authHeader).Append("\r\n");
                sb.Append("\r\n");

                byte[] req = Encoding.ASCII.GetBytes(sb.ToString());
                us.Write(req, 0, req.Length);
                us.Flush();

                Pipe(us, cs);
            }
            catch { }
            finally { try { up.Close(); } catch { } }
        }

        TcpClient ConnectUpstream()
        {
            try
            {
                TcpClient up = new TcpClient();
                IAsyncResult ar = up.BeginConnect(Options.UpstreamHost, Options.UpstreamPort, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(Options.ConnectTimeoutMs))
                {
                    try { up.Close(); } catch { }
                    return null;
                }
                up.EndConnect(ar);

                up.NoDelay = true;
                up.ReceiveBufferSize = 1048576;
                up.SendBufferSize = 262144;
                // 读超时同样为 0，否则流式响应会被判死
                up.ReceiveTimeout = 0;
                up.SendTimeout = 30000;
                return up;
            }
            catch { return null; }
        }

        // 单向转发，任一方向读到 EOF 就把另一侧也关掉
        void Pipe(NetworkStream src, NetworkStream dst)
        {
            byte[] buf = new byte[65536];
            try
            {
                while (running)
                {
                    int n = src.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                    dst.Flush();
                }
            }
            catch { }
            try { dst.Close(); } catch { }
        }

        void PipeBoth(NetworkStream a, NetworkStream b)
        {
            Thread t = new Thread(delegate() { Pipe(a, b); });
            t.IsBackground = true;
            t.Start();
            Pipe(b, a);
            try { t.Join(500); } catch { }
        }

        void WriteSimple(NetworkStream ns, string text)
        {
            try
            {
                byte[] b = Encoding.ASCII.GetBytes(text);
                ns.Write(b, 0, b.Length);
                ns.Flush();
            }
            catch { }
        }

        string ReadLine(NetworkStream ns)
        {
            StringBuilder sb = new StringBuilder();
            byte[] one = new byte[1];
            try
            {
                while (true)
                {
                    int n = ns.Read(one, 0, 1);
                    if (n <= 0) return sb.Length > 0 ? sb.ToString() : null;
                    if (one[0] == 10)
                    {
                        string s = sb.ToString();
                        if (s.EndsWith("\r")) s = s.Substring(0, s.Length - 1);
                        return s;
                    }
                    if (one[0] != 13) sb.Append((char)one[0]);
                    if (sb.Length > 8192) return sb.ToString();
                }
            }
            catch { return null; }
        }

        void DrainHeaders(NetworkStream ns)
        {
            string line;
            while ((line = ReadLine(ns)) != null)
            {
                if (line.Length == 0) break;
            }
        }

        string LocalIp()
        {
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface ni
                    in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType
                        == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation a
                        in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (a.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = a.Address.ToString();
                            if (ip.StartsWith("192.168.") || ip.StartsWith("10.")) return ip;
                        }
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }

        string BuildPac(string proxy)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("function FindProxyForURL(url, host) {\n");
            sb.Append("  host = host.toLowerCase();\n");
            sb.Append("  var list = [");
            string[] domains = Options.PacDomains;
            for (int i = 0; i < domains.Length; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("'").Append(domains[i]).Append("'");
            }
            sb.Append("];\n");
            sb.Append("  for (var i = 0; i < list.length; i++) {\n");
            sb.Append("    var d = list[i];\n");
            sb.Append("    if (host === d || host.indexOf('.' + d, host.length - d.length - 1) >= 0) return '")
              .Append(proxy).Append("';\n");
            sb.Append("  }\n");
            sb.Append("  return 'DIRECT';\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        void ErrLog(string msg)
        {
            LastError = msg;
            long now = DateTime.Now.Ticks;
            if (now - errStamp > TimeSpan.TicksPerSecond * 3)
            {
                errStamp = now;
                Log(msg);
            }
        }
    }
}
