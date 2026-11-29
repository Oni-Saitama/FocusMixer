using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace FocusMixer
{
    class Response
    {
        public int Code = 200;
        public string Type = "application/json; charset=utf-8";
        public string Cache = "no-store";
        public byte[] Body = new byte[0];

        public static Response Json(object o)
        {
            var s = new JavaScriptSerializer();
            s.MaxJsonLength = 8 * 1024 * 1024;
            return new Response { Body = Encoding.UTF8.GetBytes(s.Serialize(o)) };
        }

        public static Response Error(int code, string message)
        {
            var r = Json(new Dictionary<string, object> { { "error", message } });
            r.Code = code;
            return r;
        }

        public static Response Bytes(byte[] data, string type, string cache)
        {
            return new Response { Body = data, Type = type, Cache = cache };
        }
    }

    /// <summary>Small HTTP server, bound to 127.0.0.1 only.</summary>
    class WebServer
    {
        public delegate Response Handler(string method, string path, string body);

        readonly Handler handler;
        TcpListener listener;
        public int Port { get; private set; }

        public WebServer(Handler h) { handler = h; }

        public bool Start(int firstPort)
        {
            for (int p = firstPort; p < firstPort + 30 && listener == null; p++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    listener = l;
                    Port = p;
                }
                catch (SocketException) { }
            }
            if (listener == null) return false;
            var t = new Thread(AcceptLoop);
            t.IsBackground = true;
            t.Name = "HTTP";
            t.Start();
            return true;
        }

        public void Stop()
        {
            try { if (listener != null) listener.Stop(); } catch { }
        }

        void AcceptLoop()
        {
            while (true)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch { return; }
                ThreadPool.QueueUserWorkItem(o => Serve((TcpClient)o), c);
            }
        }

        static int FindHeaderEnd(byte[] b, int len)
        {
            for (int i = 3; i < len; i++)
                if (b[i - 3] == 13 && b[i - 2] == 10 && b[i - 1] == 13 && b[i] == 10) return i - 3;
            return -1;
        }

        void Serve(TcpClient c)
        {
            try
            {
                using (c)
                {
                    c.ReceiveTimeout = 5000;
                    c.SendTimeout = 5000;
                    c.NoDelay = true;
                    var ns = c.GetStream();
                    var buf = new byte[16384];
                    int len = 0, headerEnd = -1;
                    while (headerEnd < 0)
                    {
                        if (len == buf.Length) return;
                        int n = ns.Read(buf, len, buf.Length - len);
                        if (n <= 0) return;
                        len += n;
                        headerEnd = FindHeaderEnd(buf, len);
                    }

                    string head = Encoding.ASCII.GetString(buf, 0, headerEnd);
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    string[] first = lines[0].Split(' ');
                    if (first.Length < 2) return;
                    string method = first[0].ToUpperInvariant();
                    string path = first[1];
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int k = lines[i].IndexOf(':');
                        if (k > 0) headers[lines[i].Substring(0, k).Trim()] = lines[i].Substring(k + 1).Trim();
                    }

                    int clen = 0;
                    string cl;
                    if (headers.TryGetValue("Content-Length", out cl)) int.TryParse(cl, out clen);
                    if (clen < 0 || clen > (1 << 20)) return;
                    int bodyStart = headerEnd + 4;
                    var body = new byte[clen];
                    int have = Math.Min(Math.Max(0, len - bodyStart), clen);
                    Buffer.BlockCopy(buf, bodyStart, body, 0, have);
                    while (have < clen)
                    {
                        int n = ns.Read(body, have, clen - have);
                        if (n <= 0) return;
                        have += n;
                    }

                    Response r;
                    if (!Allowed(headers, method)) r = Response.Error(403, "Forbidden");
                    else
                    {
                        try { r = handler(method, path, Encoding.UTF8.GetString(body)) ?? Response.Error(404, "Not found"); }
                        catch (Exception ex)
                        {
                            Program.Log("HTTP " + path + ": " + ex);
                            r = Response.Error(500, ex.Message);
                        }
                    }
                    Write(ns, r);
                }
            }
            catch (IOException) { }
            catch (Exception ex) { Program.Log("HTTP: " + ex.Message); }
        }

        // Protection against requests from other websites (DNS rebinding / CSRF)
        bool Allowed(Dictionary<string, string> headers, string method)
        {
            string host;
            if (!headers.TryGetValue("Host", out host)) return false;
            if (host != "127.0.0.1:" + Port && host != "localhost:" + Port) return false;
            string origin;
            if (headers.TryGetValue("Origin", out origin) &&
                origin != "http://127.0.0.1:" + Port && origin != "http://localhost:" + Port) return false;
            if (method == "POST")
            {
                string ct;
                if (!headers.TryGetValue("Content-Type", out ct) || !ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        static void Write(Stream ns, Response r)
        {
            string reason = r.Code == 200 ? "OK" : r.Code == 403 ? "Forbidden" : r.Code == 404 ? "Not Found" : "Internal Server Error";
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(r.Code).Append(' ').Append(reason).Append("\r\n");
            sb.Append("Content-Type: ").Append(r.Type).Append("\r\n");
            sb.Append("Content-Length: ").Append(r.Body.Length).Append("\r\n");
            sb.Append("Cache-Control: ").Append(r.Cache).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] h = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(h, 0, h.Length);
            ns.Write(r.Body, 0, r.Body.Length);
            ns.Flush();
        }
    }
}
