using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web;
using System.Web.Script.Serialization;

namespace V2RaySubUpdater
{
    public class Node
    {
        public string Scheme = "";
        public string Host = "";
        public int Port = 0;
        public string Id = "";
        public string Link = "";
        public string Name = "";
        public string Source = "";
        public string Transport = "";
        public string Sni = "";
        public bool TLS = false;
        public bool Reality = false;
        public int Score = 0;
        public bool Reachable = false;
    }

    class ConnState { public Node Node; public TcpClient Client; public IAsyncResult Result; }

    class Program
    {
        static string AppDir = "";
        // format: subscriptionUrl|tag|freshnessProofPage
        // The proof page must show today's or yesterday's date, otherwise the source is skipped.
        // {YEAR} {MONTH} {DATE} {DATE_COMPACT} are expanded to today, then yesterday if unavailable.
        static readonly string[] DefaultSources = new string[] {
            "https://raw.githubusercontent.com/free-nodes/v2rayfree/main/sub|free-nodes|https://raw.githubusercontent.com/free-nodes/v2rayfree/main/README.md",
            "https://raw.githubusercontent.com/haiwanai/free-nodes/main/sub.txt|haiwanai|https://raw.githubusercontent.com/haiwanai/free-nodes/main/README.md",
            "https://radarhub.top/v2ray.txt|nodesradar|https://raw.githubusercontent.com/nodesradar/nodesradar-en/main/README.md",
            "https://nodesub.stairnode.com/{YEAR}/{MONTH}/stair-{DATE_COMPACT}.txt|stairnode|https://www.stairnode.com/daily/"
        };

        static void Main()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            AppDir = AppDomain.CurrentDomain.BaseDirectory;

            Dictionary<string, object> cfg = LoadConfig(Path.Combine(AppDir, "config.json"));
            int maxNodes = GetInt(cfg, "maxNodes", 200);
            int minScore = GetInt(cfg, "minScore", 5);
            int timeout = GetInt(cfg, "tcpTimeoutMs", 2500);
            bool doTest = GetBool(cfg, "enableTcpTest", true);

            Console.WriteLine("=== V2Ray subscription updater ===");
            Console.WriteLine("UTC " + DateTime.UtcNow.ToString("u"));

            var seen = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            var freshSkipped = new List<string>();
            var freshAccepted = new List<string>();
            int rawLinks = 0;

            foreach (string entry in GetSources(cfg))
            {
                string[] parts = entry.Split('|');
                string urlTemplate = parts[0].Trim();
                string tag = parts.Length > 1 ? parts[1].Trim() : "other";
                string proof = parts.Length > 2 ? parts[2].Trim() : "";

                // Step 1: freshness gate - only today's or yesterday's updates are allowed.
                if (!IsFresh(proof.Length > 0 ? Fetch(proof) : ""))
                {
                    Console.WriteLine("SKIP [" + tag + "] - update date not today/yesterday (proof: " +
                        (proof.Length > 0 ? proof : "none") + ")");
                    freshSkipped.Add(tag);
                    continue;
                }

                // Step 2: resolve dated URLs (today first, then yesterday).
                string url = "";
                string raw = "";
                foreach (DateTime d in new DateTime[] { DateTime.Today, DateTime.Today.AddDays(-1) })
                {
                    string candidate = ResolveUrl(urlTemplate, d);
                    raw = Fetch(candidate);
                    if (!string.IsNullOrEmpty(raw)) { url = candidate; break; }
                }
                if (string.IsNullOrEmpty(raw))
                {
                    Console.WriteLine("SKIP [" + tag + "] - subscription endpoint returned no data");
                    freshSkipped.Add(tag);
                    continue;
                }

                string text = DecodeMaybeBase64(raw);
                if (proof.Length == 0 && !IsFresh(raw) && !IsFresh(text))
                {
                    Console.WriteLine("SKIP [" + tag + "] - no date proof in source content");
                    freshSkipped.Add(tag);
                    continue;
                }

                Console.WriteLine("Fetching [" + tag + "] " + url + "  [freshness: OK]");
                freshAccepted.Add(tag);
                List<string> links = ExtractLinks(text);
                rawLinks += links.Count;
                Console.WriteLine("  links found: " + links.Count);

                foreach (string link in links)
                {
                    Node n = ParseLink(link, tag);
                    if (n == null) continue;
                    n.Score = Score(n);
                    string key = n.Scheme + "|" + n.Host.ToLowerInvariant() + ":" + n.Port + "|" + (n.Id ?? "").ToLowerInvariant();
                    Node old;
                    if (!seen.TryGetValue(key, out old) || n.Score > old.Score) seen[key] = n;
                }
            }

            List<Node> all = seen.Values.OrderByDescending(x => x.Score).ToList();
            Console.WriteLine("Total raw links : " + rawLinks);
            Console.WriteLine("Unique nodes    : " + all.Count);

            List<Node> picked = all.Where(x => x.Score >= minScore).Take(maxNodes).ToList();
            Console.WriteLine("After score >= " + minScore + " : " + picked.Count);

            if (doTest)
            {
                Console.WriteLine("TCP reachability test (" + timeout + " ms, parallel batches)...");
                TestReachability(picked, timeout, 48);
                int before = picked.Count;
                picked = picked.Where(x => x.Reachable).ToList();
                Console.WriteLine("Reachable       : " + picked.Count + "/" + before);
            }

            string joined = string.Join("\n", picked.Select(x => x.Link));
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(joined));

            string subPath = Path.Combine(AppDir, "subscription.txt");
            string allPath = Path.Combine(AppDir, "all_nodes.txt");
            string listPath = Path.Combine(AppDir, "nodes.txt");
            string reportPath = Path.Combine(AppDir, "report.txt");

            File.WriteAllText(subPath, b64, new UTF8Encoding(false));
            File.WriteAllText(allPath, string.Join("\n", all.Select(x => x.Link)), new UTF8Encoding(false));

            var sb = new StringBuilder();
            sb.AppendLine("# Generated " + DateTime.UtcNow.ToString("u"));
            sb.AppendLine("# Heuristic CN-friendly ranking - NOT verified from mainland China.");
            sb.AppendLine("# score | protocol | host:port | name");
            foreach (Node n in picked)
            {
                string name = (n.Name ?? "").Replace("\r", " ").Replace("\n", " ");
                sb.AppendLine(n.Score + " | " + n.Scheme + " | " + n.Host + ":" + n.Port + " | " + name);
            }
            File.WriteAllText(listPath, sb.ToString(), new UTF8Encoding(false));

            var rep = new StringBuilder();
            rep.AppendLine("Generated (UTC): " + DateTime.UtcNow.ToString("u"));
            rep.AppendLine("Freshness gate: only sources updated " +
                DateTime.Today.ToString("yyyy-MM-dd") + " or " +
                DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd") + " are accepted.");
            rep.AppendLine("Accepted sources: " + (freshAccepted.Count > 0 ? string.Join(", ", freshAccepted) : "none"));
            rep.AppendLine("Skipped sources: " + (freshSkipped.Count > 0 ? string.Join(", ", freshSkipped) : "none"));
            rep.AppendLine("Raw links: " + rawLinks);
            rep.AppendLine("Unique nodes: " + all.Count);
            rep.AppendLine("After heuristic filter: " + all.Count(x => x.Score >= minScore));
            rep.AppendLine("Final nodes in subscription: " + picked.Count);
            rep.AppendLine("");
            rep.AppendLine("By protocol:");
            foreach (var g in picked.GroupBy(x => x.Scheme).OrderByDescending(g => g.Count()))
                rep.AppendLine("  " + g.Key + ": " + g.Count());
            rep.AppendLine("");
            rep.AppendLine("By source:");
            foreach (var g in all.GroupBy(x => x.Source).OrderByDescending(g => g.Count()))
                rep.AppendLine("  " + g.Key + ": " + g.Count());
            rep.AppendLine("");
            rep.AppendLine("DISCLAIMER: ranking is a heuristic (TLS/Reality/WS/CDN preference plus");
            rep.AppendLine("China-focused upstream sources). It is NOT a real test from inside mainland");
            rep.AppendLine("China. Free public nodes are untrusted: do not use them for banking,");
            rep.AppendLine("private accounts, or sensitive traffic.");
            File.WriteAllText(reportPath, rep.ToString(), new UTF8Encoding(false));

            Console.WriteLine("Wrote: subscription.txt, all_nodes.txt, nodes.txt, report.txt");
            PublishGist(b64, cfg);
            Console.WriteLine("Done.");
        }

        static Dictionary<string, object> LoadConfig(string path)
        {
            var ser = new JavaScriptSerializer();
            if (!File.Exists(path))
            {
                var d = new Dictionary<string, object>();
                d["githubToken"] = "";
                d["gistId"] = "";
                d["gistPublic"] = true;
                d["gistDescription"] = "Merged free V2Ray subscription (heuristic CN-friendly)";
                d["maxNodes"] = 200;
                d["minScore"] = 5;
                d["tcpTimeoutMs"] = 2500;
                d["enableTcpTest"] = true;
                File.WriteAllText(path, ser.Serialize(d), new UTF8Encoding(false));
                Console.WriteLine("Created config.json - add your GitHub token there to publish the Gist.");
                return d;
            }
            try { return ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8)); }
            catch (Exception ex) { Console.WriteLine("Config error: " + ex.Message); return new Dictionary<string, object>(); }
        }

        static List<string> GetSources(Dictionary<string, object> cfg)
        {
            var list = new List<string>();
            object v;
            if (cfg.TryGetValue("sources", out v) && v is IEnumerable)
                foreach (object o in (IEnumerable)v)
                    if (o != null && o.ToString().Trim().Length > 0) list.Add(o.ToString());
            if (list.Count == 0) list.AddRange(DefaultSources);
            return list;
        }

        static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            object v; if (d.TryGetValue(k, out v) && v != null) return v.ToString(); return def;
        }
        static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            int i; return int.TryParse(GetStr(d, k, ""), out i) ? i : def;
        }
        static bool GetBool(Dictionary<string, object> d, string k, bool def)
        {
            bool b; return bool.TryParse(GetStr(d, k, ""), out b) ? b : def;
        }
        static string ObjStr(Dictionary<string, object> d, string k)
        {
            object v; if (d != null && d.TryGetValue(k, out v) && v != null) return v.ToString(); return "";
        }
        static int ObjInt(Dictionary<string, object> d, string k)
        {
            int i; int.TryParse(ObjStr(d, k), out i); return i;
        }

        static string ResolveUrl(string template, DateTime d)
        {
            return template.Replace("{YEAR}", d.Year.ToString("D4"))
                           .Replace("{MONTH}", d.Month.ToString("D2"))
                           .Replace("{DATE}", d.ToString("yyyy-MM-dd"))
                           .Replace("{DATE_COMPACT}", d.ToString("yyyyMMdd"));
        }

        static bool IsFresh(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (DateTime d in new DateTime[] { DateTime.Today, DateTime.Today.AddDays(-1) })
            {
                string[] tokens = new string[] {
                    d.ToString("yyyy-MM-dd"),
                    d.ToString("yyyy/MM/dd"),
                    d.ToString("yyyy.MM.dd"),
                    d.ToString("yyyy年M月d日"),
                    d.ToString("yyyyMMdd"),
                    d.ToString("MM-dd"),
                    d.ToString("M月d日")
                };
                foreach (string token in tokens)
                    if (text.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        static string Fetch(string url)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "Mozilla/5.0 (compatible; V2RaySubUpdater/1.0)";
                req.Timeout = 30000;
                req.ReadWriteTimeout = 30000;
                req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8, true))
                    return sr.ReadToEnd();
            }
            catch (Exception ex) { Console.WriteLine("  FETCH FAILED: " + ex.Message); return ""; }
        }

        static string DecodeMaybeBase64(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            string s = Regex.Replace(raw, "\\s+", "");
            if (s.Length < 40 || s.Length % 4 != 0) return raw;
            if (!Regex.IsMatch(s, "^[A-Za-z0-9+/]+={0,2}$")) return raw;
            try
            {
                string t = Encoding.UTF8.GetString(Convert.FromBase64String(s));
                if (t.IndexOf("://") > 0) return t;
            }
            catch { }
            return raw;
        }

        static List<string> ExtractLinks(string text)
        {
            var res = new List<string>();
            foreach (string line in text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string l = line.Trim();
                if (Regex.IsMatch(l, "^(vmess|vless|trojan|ss|ssr|hysteria2|hy2|tuic)://", RegexOptions.IgnoreCase))
                    res.Add(l);
            }
            if (res.Count == 0)
                foreach (Match m in Regex.Matches(text, "(?:vmess|vless|trojan|ss|ssr|hysteria2|hy2|tuic)://[^\\s\\r\\n\"']+", RegexOptions.IgnoreCase))
                    res.Add(m.Value);
            return res;
        }

        static Node ParseLink(string link, string source)
        {
            int p = link.IndexOf("://");
            if (p < 0) return null;
            var n = new Node { Link = link, Source = source };
            n.Scheme = link.Substring(0, p).ToLowerInvariant();
            string rest = link.Substring(p + 3);
            string frag = "";
            int h = rest.IndexOf('#');
            if (h >= 0) { frag = rest.Substring(h + 1); rest = rest.Substring(0, h); }
            try { n.Name = HttpUtility.UrlDecode(frag); } catch { n.Name = frag; }

            if (n.Scheme == "vmess")
            {
                try
                {
                    string json = Encoding.UTF8.GetString(Convert.FromBase64String(rest.Trim()));
                    var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    n.Host = ObjStr(d, "add"); n.Port = ObjInt(d, "port"); n.Id = ObjStr(d, "id");
                    n.Transport = ObjStr(d, "net");
                    n.TLS = ObjStr(d, "tls").Equals("tls", StringComparison.OrdinalIgnoreCase);
                    n.Sni = ObjStr(d, "sni");
                    if (string.IsNullOrEmpty(n.Name)) n.Name = ObjStr(d, "ps");
                }
                catch { return null; }
            }
            else if (n.Scheme == "ss" || n.Scheme == "ssr")
            {
                int at = rest.LastIndexOf('@');
                if (at < 0) return null;
                string userinfo = rest.Substring(0, at);
                if (n.Scheme == "ss")
                {
                    try { n.Id = Encoding.UTF8.GetString(Convert.FromBase64String(userinfo)); }
                    catch { n.Id = HttpUtility.UrlDecode(userinfo); }
                }
                else n.Id = userinfo;
                ParseHostPort(rest.Substring(at + 1), n);
                n.Transport = n.Scheme;
            }
            else
            {
                int at = rest.LastIndexOf('@');
                if (at < 0) return null;
                n.Id = Url(rest.Substring(0, at));
                string hpq = rest.Substring(at + 1);
                string query = "";
                int q = hpq.IndexOf('?');
                if (q >= 0) { query = hpq.Substring(q + 1); hpq = hpq.Substring(0, q); }
                ParseHostPort(hpq, n);
                var pars = ParseQuery(query);
                string sec = Q(pars, "security");
                n.Reality = sec.Equals("reality", StringComparison.OrdinalIgnoreCase);
                n.TLS = n.Reality || sec.Equals("tls", StringComparison.OrdinalIgnoreCase)
                    || n.Scheme == "trojan" || n.Scheme == "hysteria2" || n.Scheme == "hy2" || n.Scheme == "tuic";
                n.Transport = Q(pars, "type");
                n.Sni = Q(pars, "sni");
                if (string.IsNullOrEmpty(n.Sni)) n.Sni = Q(pars, "host");
            }

            if (string.IsNullOrEmpty(n.Host) || n.Port <= 0 || n.Port > 65535) return null;
            return n;
        }

        static void ParseHostPort(string hp, Node n)
        {
            hp = hp.Trim();
            if (hp.StartsWith("["))
            {
                int e = hp.IndexOf(']');
                if (e > 0)
                {
                    n.Host = hp.Substring(1, e - 1);
                    if (e + 1 < hp.Length && hp[e + 1] == ':') int.TryParse(hp.Substring(e + 2), out n.Port);
                    return;
                }
            }
            int c = hp.LastIndexOf(':');
            if (c > 0) { n.Host = hp.Substring(0, c); int.TryParse(hp.Substring(c + 1), out n.Port); }
            else { n.Host = hp; n.Port = 443; }
        }

        static string Url(string s) { try { return HttpUtility.UrlDecode(s); } catch { return s; } }
        static string Q(Dictionary<string, string> d, string k)
        {
            string v; return d.TryGetValue(k, out v) ? v : "";
        }
        static Dictionary<string, string> ParseQuery(string q)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(q)) return d;
            foreach (string part in q.Split('&'))
            {
                int i = part.IndexOf('=');
                if (i < 0) { d[Url(part)] = ""; continue; }
                string k = Url(part.Substring(0, i)), v = Url(part.Substring(i + 1));
                if (!d.ContainsKey(k)) d[k] = v;
            }
            return d;
        }

        static bool IsIp(string h)
        {
            if (string.IsNullOrEmpty(h)) return false;
            return Regex.IsMatch(h, "^\\d{1,3}(\\.\\d{1,3}){3}$") || h.Contains(":");
        }
        static bool IsDomain(string h) { return !string.IsNullOrEmpty(h) && !IsIp(h) && h.Contains("."); }

        static int Score(Node n)
        {
            int s = 0;
            if (n.Reality) s += 5;
            else if (n.TLS) s += 4;

            string t = (n.Transport ?? "").ToLowerInvariant();
            if (t == "ws" || t == "xhttp" || t == "httpupgrade" || t == "grpc") s += 3;
            if (n.Port == 443 || n.Port == 8443 || n.Port == 2053 || n.Port == 2096 || n.Port == 2087 || n.Port == 2083) s += 2;
            if (IsDomain(n.Host)) s += 1;

            string sni = (n.Sni ?? "").ToLowerInvariant();
            if (sni.EndsWith(".pages.dev") || sni.EndsWith(".workers.dev") || sni.EndsWith(".vercel.app") ||
                sni.EndsWith(".netlify.app") || sni.EndsWith(".cloudflare.com") || sni.EndsWith(".fastly.net")) s += 2;

            if (n.Scheme == "ss" || n.Scheme == "ssr") s -= 7;
            if (!n.TLS && !n.Reality && (t == "tcp" || t == "raw" || t == "")) s -= 5;
            if (IsIp(n.Host) && !n.TLS) s -= 3;
            if (n.Source == "stairnode" || n.Source == "haiwanai") s += 2;
            return s;
        }

        static void TestReachability(List<Node> nodes, int timeout, int batchSize)
        {
            for (int start = 0; start < nodes.Count; start += batchSize)
            {
                var states = new List<ConnState>();
                var handles = new List<WaitHandle>();
                int end = Math.Min(start + batchSize, nodes.Count);
                for (int i = start; i < end; i++)
                {
                    var st = new ConnState { Node = nodes[i] };
                    try
                    {
                        st.Client = new TcpClient();
                        st.Result = st.Client.BeginConnect(st.Node.Host, st.Node.Port, null, null);
                        handles.Add(st.Result.AsyncWaitHandle);
                    }
                    catch { st.Client = null; }
                    states.Add(st);
                }
                if (handles.Count > 0) WaitHandle.WaitAll(handles.ToArray(), timeout, false);
                foreach (var st in states)
                {
                    if (st.Client == null) continue;
                    try { if (st.Result.IsCompleted) { st.Client.EndConnect(st.Result); st.Node.Reachable = true; } }
                    catch { }
                    try { st.Client.Close(); } catch { }
                }
            }
        }

        static string ReadMasked()
        {
            var sb = new StringBuilder();
            try
            {
                ConsoleKeyInfo key;
                while ((key = Console.ReadKey(true)).Key != ConsoleKey.Enter)
                {
                    if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
                    {
                        sb.Length--;
                        Console.Write("\b \b");
                    }
                    else if (!char.IsControl(key.KeyChar))
                    {
                        sb.Append(key.KeyChar);
                        Console.Write("*");
                    }
                }
                Console.WriteLine();
                return sb.ToString();
            }
            catch
            {
                return Console.ReadLine() ?? "";
            }
        }

        static void PublishGist(string content, Dictionary<string, object> cfg)
        {
            string token = GetStr(cfg, "githubToken", "").Trim();
            if (token.Length == 0)
            {
                Console.Write("GitHub token (hidden input; saved to config.json, Enter to skip): ");
                token = ReadMasked().Trim();
                if (token.Length > 0)
                {
                    cfg["githubToken"] = token;
                    File.WriteAllText(Path.Combine(AppDir, "config.json"),
                        new JavaScriptSerializer().Serialize(cfg), new UTF8Encoding(false));
                }
                else
                {
                    Console.WriteLine("GitHub token is empty -> Gist publish skipped.");
                    Console.WriteLine("Run again and paste a token, or add 'githubToken' to config.json.");
                    return;
                }
            }
            try
            {
                var ser = new JavaScriptSerializer();
                string gistId = GetStr(cfg, "gistId", "").Trim();
                var file = new Dictionary<string, object> { { "content", content } };
                var files = new Dictionary<string, object> { { "subscription.txt", file } };
                var body = new Dictionary<string, object> {
                    { "description", GetStr(cfg, "gistDescription", "Merged free V2Ray subscription") },
                    { "public", GetBool(cfg, "gistPublic", true) },
                    { "files", files }
                };
                string url = gistId.Length == 0 ? "https://api.github.com/gists" : "https://api.github.com/gists/" + gistId;
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = gistId.Length == 0 ? "POST" : "PATCH";
                req.ContentType = "application/json";
                req.Accept = "application/vnd.github+json";
                req.UserAgent = "V2RaySubUpdater";
                req.Headers["Authorization"] = "Bearer " + token;
                byte[] data = Encoding.UTF8.GetBytes(ser.Serialize(body));
                req.ContentLength = data.Length;
                using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var rd = ser.Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                    string id = ObjStr(rd, "id");
                    string login = "";
                    object owner;
                    if (rd.TryGetValue("owner", out owner) && owner is Dictionary<string, object>)
                        login = ObjStr((Dictionary<string, object>)owner, "login");
                    cfg["gistId"] = id;
                    File.WriteAllText(Path.Combine(AppDir, "config.json"), ser.Serialize(cfg), new UTF8Encoding(false));
                    string stableRaw = "https://gist.githubusercontent.com/" + login + "/" + id + "/raw/subscription.txt";
                    string page = "https://gist.github.com/" + login + "/" + id;
                    File.WriteAllText(Path.Combine(AppDir, "subscription_url.txt"), stableRaw + "\n" + page + "\n", new UTF8Encoding(false));
                    Console.WriteLine("Gist published: " + page);
                    Console.WriteLine("Subscription URL: " + stableRaw);
                }
            }
            catch (Exception ex) { Console.WriteLine("Gist publish failed: " + ex.Message); }
        }
    }
}
