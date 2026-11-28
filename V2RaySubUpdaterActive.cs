using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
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
        public int Score = 0;          // heuristic source quality only (stable)
        public int RankScore = 0;      // Score + latency bonus (used for ordering)
        public int LatencyMs = -1;
        public bool Reachable = false;
    }

    class ConnState
    {
        public Node Node;
        public TcpClient Client;
        public System.Diagnostics.Stopwatch Watch;
        public int LatencyMs = -1;
        public bool Ok = false;
        public bool Done = false;
        public WaitHandle Handle = null;
        public IPAddress[] Ips = null;   // validated addresses to try in order
        public int IpIndex = 0;
        public object Sync = new object();
    }

    class Candidate
    {
        public string Url = "";
        public string Title = "";
        public string Snippet = "";
        public string Engine = "";
        public DateTime? DateHint = null;
        public int Score = 0;
    }

    class PageInfo
    {
        public DateTime? Date = null;
        public List<string> Links = new List<string>();
        public List<string> Nodes = new List<string>();
    }

    class SourceRecord
    {
        public string UrlTemplate = "";
        public string Tag = "";
        public string Proof = "";
        public string LastOk = "";
        // Keep only the decoded links from the discovery probe, not the whole (up to 5 MB)
        // response body. This avoids holding hundreds of megabytes for the whole run.
        public List<string> ProbeLinks = null;
        public int Fails = 0;
    }

    class Program
    {
        static string AppDir = "";
        static string LogPath = "";
        static string lastFetchStatus = "";
        static string lastFetchError = "";
        static bool lastFetchTransient = false;  // budget/deadline/network/rate-limit, not a real engine failure
        static long lastFetchBytes = 0;
        static int uaIndex = 0;
        static string CurrentApiToken = "";     // env/config token, used only for api.github.com
        static int fetchCount = 0;              // global request budget for one run
        static int maxFetchRequests = 1200;
        static long runStartMs = 0;
        static int runDeadlineMs = 40 * 60 * 1000;
        static int lastApiStatus = 0;

        static readonly string[] UserAgents = new string[] {
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:125.0) Gecko/20100101 Firefox/125.0",
            "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Safari/605.1.15",
            "Mozilla/5.0 (compatible; V2RaySubUpdater/2.0)"
        };

        // Queries are templated so the search always asks for the current date.
        static readonly string[] QueryTemplates = new string[] {
            "免费 v2ray 节点 每日更新 订阅",
            "免费v2ray订阅 每日更新 网站 {ISO}",
            "v2ray 节点 今日更新 免费订阅地址",
            "clash v2ray 免费节点 每日更新 {CN}",
            "免费机场节点 每天更新 订阅链接 {ISO}",
            "免费节点 今日实测可用 订阅 {COMPACT}",
            "free v2ray subscription updated {ISO}",
            "free vless vmess nodes daily updated github",
            "free clash subscription daily updated nodes {ISO}"
        };

        static readonly string[] Engines = new string[] { "github", "ddg", "bing", "google" };

        static void Main(string[] args)
        {
            try { MainCore(args); }
            catch (Exception ex)
            {
                string msg = Sanitize(ex.Message);
                if (msg.Length > 400) msg = msg.Substring(0, 400);
                string stack = Sanitize(ex.StackTrace ?? "");
                if (stack.Length > 1200) stack = stack.Substring(0, 1200);
                Console.Error.WriteLine("Fatal error: " + msg + "\n" + stack);
                try { Trace("FATAL: " + msg + "\n" + stack); } catch { }
                Environment.ExitCode = 1;
            }
        }

        static void MainCore(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            AppDir = AppDomain.CurrentDomain.BaseDirectory;
            LogPath = Path.Combine(AppDir, "search_log.txt");
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }

            Dictionary<string, object> cfg = LoadConfig(Path.Combine(AppDir, "config.json"));
            runStartMs = Environment.TickCount;
            maxFetchRequests = ClampInt(GetInt(cfg, "maxFetchRequests", 1200), 50, 10000);
            runDeadlineMs = ClampInt(GetInt(cfg, "runDeadlineMinutes", 40), 5, 180) * 60 * 1000;
            CurrentApiToken = ReadApiToken(cfg); // discovery uses token only for api.github.com

            // --publish-only: upload the existing subscription.txt without searching again.
            if (args != null && args.Any(a =>
                    a.Equals("--publish-only", StringComparison.OrdinalIgnoreCase) ||
                    a.Equals("publish", StringComparison.OrdinalIgnoreCase)))
            {
                string local = Path.Combine(AppDir, "subscription.txt");
                if (!File.Exists(local))
                {
                    Console.WriteLine("subscription.txt not found - run a full update first.");
                    Environment.ExitCode = 1;
                    return;
                }
                string existing = File.ReadAllText(local, Encoding.UTF8).Trim();
                string localClash = Path.Combine(AppDir, "free_clash.yaml");
                string clashExisting = File.Exists(localClash) ? File.ReadAllText(localClash, Encoding.UTF8) : "";
                Console.WriteLine("=== Publish only ===");
                Console.WriteLine("Local subscription.txt: " + existing.Length + " chars");
                Console.WriteLine("Local free_clash.yaml: " + (clashExisting.Length > 0 ? clashExisting.Length + " chars" : "not found"));
                int decodedLinks;
                if (!ValidateSubscriptionText(existing, out decodedLinks) || decodedLinks < 1)
                {
                    Console.WriteLine("Refusing to publish: subscription.txt is empty or not a valid Base64 node list.");
                    Environment.ExitCode = 1;
                    return;
                }
                if (GetBool(cfg, "publishClash", true))
                {
                    int clashProxies = CountClashProxies(clashExisting);
                    if (clashProxies < 1)
                    {
                        Console.WriteLine("Refusing to publish: free_clash.yaml has no usable proxies.");
                        Environment.ExitCode = 1;
                        return;
                    }
                }
                Console.WriteLine("Validated " + decodedLinks + " nodes in subscription.txt.");
                if (!Publish(existing, clashExisting, cfg)) Environment.ExitCode = 1;
                return;
            }

            try
            {
                File.WriteAllText(LogPath,
                    "=== Search trace " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===\r\n" +
                    "Today/yesterday gate: " + DateTime.Today.ToString("yyyy-MM-dd") + " / " +
                    DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd") + "\r\n",
                    new UTF8Encoding(false));
            }
            catch { }
            int maxNodes = ClampInt(GetInt(cfg, "maxNodes", 200), 1, 5000);
            string dedupMode = (GetStr(cfg, "dedupMode", "endpoint") ?? "").Trim().ToLowerInvariant();
            if (dedupMode != "full" && dedupMode != "route") dedupMode = "endpoint";
            int minScore = ClampInt(GetInt(cfg, "minScore", 5), -100, 100);
            int timeout = ClampInt(GetInt(cfg, "tcpTimeoutMs", 2500), 250, 60000);
            bool doTest = GetBool(cfg, "enableTcpTest", true);
            int maxCandidates = ClampInt(GetInt(cfg, "maxCandidates", 40), 1, 500);
            int searchPages = ClampInt(GetInt(cfg, "searchPages", 2), 1, 10);
            bool discovery = GetBool(cfg, "enableDiscovery", true);

            // Everything that can change (engines and query wording) is read from
            // config.json, so no rebuild is needed to adapt. No seed sites are used:
            // every candidate must come from a live search engine result.
            List<string> engines = GetList(cfg, "engines", new List<string>(Engines));
            List<string> queries = GetList(cfg, "queries", new List<string>(QueryTemplates));
            string healthPath = Path.Combine(AppDir, "engine_health.tsv");
            Dictionary<string, int> engineHealth = LoadEngineHealth(healthPath);

            Console.WriteLine("=== V2Ray subscription updater (active discovery) ===");
            Console.WriteLine("UTC " + DateTime.UtcNow.ToString("u"));
            Console.WriteLine("Today / yesterday gate: " +
                DateTime.Today.ToString("yyyy-MM-dd") + " / " + DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"));

            // This file is now only an audit trail of what this run discovered.
            // It is never read back as a source: all sources must come from search.
            string cachePath = Path.Combine(AppDir, "discovered_sources.tsv");
            var sources = new List<SourceRecord>();
            var accepted = new List<SourceRecord>();
            var inlineNodes = new List<string>();

            // ---------- 1. SEARCH-ONLY DISCOVERY ----------
            // No seed sites and no cached sources: every candidate below comes from
            // a live search engine result produced by this run.
            if (discovery)
            {
                Console.WriteLine("");
                Console.WriteLine("[1] Searching engines first: " + string.Join(", ", engines));
                List<Candidate> candidates = SearchAll(engines, queries, engineHealth, maxCandidates * 3, searchPages);
                SaveEngineHealth(healthPath, engineHealth);
                candidates = candidates.GroupBy(x => x.Url).Select(g => g.OrderByDescending(c => c.Score).First())
                                       .OrderByDescending(x => x.Score).Take(maxCandidates).ToList();

                Trace("  CANDIDATES to inspect: " + candidates.Count);
                foreach (Candidate c in candidates)
                {
                    Trace("  INSPECT [" + c.Engine + "] " + c.Url);
                    PageInfo info = InspectPage(c);
                    DateTime? d = info.Date.HasValue ? info.Date : c.DateHint;
                    string host = Host(c.Url);
                    Trace("    page date=" + (info.Date.HasValue ? info.Date.Value.ToString("yyyy-MM-dd") : "none") +
                          "  hints=" + (c.DateHint.HasValue ? c.DateHint.Value.ToString("yyyy-MM-dd") : "none") +
                          "  links=" + info.Links.Count + "  nodeLinks=" + info.Nodes.Count +
                          "  HTTP=" + lastFetchStatus);
                    if (!d.HasValue || !IsFreshDate(d.Value))
                    {
                        Trace("    SKIP stale/no-date: " + (d.HasValue ? d.Value.ToString("yyyy-MM-dd") : "none"));
                        continue;
                    }

                    List<string> subs = PickSubscriptionLinks(info.Links);
                    List<string> currentLinks = info.Links;

                    // Up to two extra hops: index -> dated article -> subscription page.
                    for (int depth = 0; depth < 2 && subs.Count == 0 && info.Nodes.Count == 0; depth++)
                    {
                        List<string> nexts = FindDateLinkedPages(currentLinks, d.Value);
                        if (nexts.Count == 0) break;
                        bool advanced = false;
                        foreach (string next in nexts)
                        {
                            Trace("    HOP" + (depth + 1) + " -> " + next);
                            PageInfo hop = InspectPage(new Candidate { Url = next, Engine = "hop" });
                            Trace("      date=" + (hop.Date.HasValue ? hop.Date.Value.ToString("yyyy-MM-dd") : "none") +
                                  "  links=" + hop.Links.Count + "  nodeLinks=" + hop.Nodes.Count);
                            info.Nodes.AddRange(hop.Nodes);
                            subs = PickSubscriptionLinks(hop.Links);
                            if (subs.Count > 0 || hop.Nodes.Count > 0) { advanced = true; break; }
                            currentLinks = hop.Links;
                            advanced = true;
                        }
                        if (!advanced) break;
                    }

                    Trace("    subscriptions found: " + subs.Count +
                          (subs.Count > 0 ? " -> " + string.Join(" ; ", subs) : ""));
                    if (subs.Count == 0 && info.Nodes.Count == 0)
                    {
                        Trace("    SKIP no subscription/nodes");
                        continue;
                    }

                    bool acceptedAny = false;
                    foreach (string sub in subs)
                    {
                        string probeUrl = sub.Contains("{") ? ResolveUrl(sub, d.Value) : sub;
                        if (probeUrl == "")
                        {
                            Trace("      SKIP unresolved date template: " + sub);
                            continue;
                        }
                        DateTime? urlDate = ExtractDateFromUrl(probeUrl);
                        if (urlDate.HasValue && !IsFreshDate(urlDate.Value))
                        {
                            Trace("      SKIP stale URL date " + urlDate.Value.ToString("yyyy-MM-dd") + ": " + probeUrl);
                            continue;
                        }
                        string probe = Fetch(probeUrl);
                        Trace("    probe " + sub + " -> HTTP " + lastFetchStatus + "  " + lastFetchBytes +
                              " chars" + (lastFetchError.Length > 0 ? "  ERR=" + lastFetchError : ""));
                        if (string.IsNullOrEmpty(probe)) { Trace("      SKIP dead subscription endpoint"); continue; }
                        // Keep only compact decoded links; never retain the full page body.
                        List<string> probeLinks = LinksFromText(probe);

                        string template = GeneralizeUrl(sub, d.Value);
                        if (sources.Any(x => x.UrlTemplate == template))
                        {
                            Trace("      SKIP duplicate template: " + template);
                            continue;
                        }

                        string tag = TagFromHost(sub);
                        var rec = new SourceRecord {
                            UrlTemplate = template,
                            Tag = tag,
                            Proof = c.Url,
                            LastOk = d.Value.ToString("yyyy-MM-dd"),
                            ProbeLinks = probeLinks,
                            Fails = 0
                        };
                        sources.Add(rec);
                        accepted.Add(rec);
                        acceptedAny = true;
                        Trace("      ACCEPT [" + tag + "] date=" + d.Value.ToString("yyyy-MM-dd") + " -> " + template);
                    }

                    // No subscription link, but the page itself embeds node links: keep the page as a source.
                    if (!acceptedAny && info.Nodes.Count > 0)
                    {
                        string template = GeneralizeUrl(c.Url, d.Value);
                        if (!sources.Any(x => x.UrlTemplate == template))
                        {
                            var rec = new SourceRecord {
                                UrlTemplate = template,
                                Tag = TagFromHost(c.Url),
                                Proof = "self",
                                LastOk = d.Value.ToString("yyyy-MM-dd"),
                                // InspectPage already fetched this page. Reuse its links instead
                                // of fetching the same inline source a second time.
                                ProbeLinks = new List<string>(info.Nodes),
                                Fails = 0
                            };
                            sources.Add(rec);
                            accepted.Add(rec);
                            Trace("      ACCEPT INLINE PAGE " + template);
                        }
                    }
                    inlineNodes.AddRange(info.Nodes);
                }
            }

            // ---------- 2. SEARCH-ONLY: cache is written, never reused ----------
            Console.WriteLine("");
            Trace("[2] Search-only mode: cached sources are NOT reused (" + sources.Count + " accepted from search)");
            SaveSources(cachePath, sources);

            // ---------- 3. Collect links from all accepted sources ----------
            Console.WriteLine("");
            Trace("[3] Collecting nodes from " + accepted.Count + " fresh sources");
            var seen = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            int rawLinks = 0;
            foreach (SourceRecord s in accepted)
            {
                List<string> links = s.ProbeLinks;
                if (links == null)
                {
                    string raw = FetchAnyDate(s.UrlTemplate);
                    if (string.IsNullOrEmpty(raw)) { Trace("  FETCH FAILED [" + s.Tag + "] " + s.UrlTemplate); continue; }
                    links = LinksFromText(raw);
                }
                rawLinks += links.Count;
                Trace("  [" + s.Tag + "] " + links.Count + " links  from " + s.UrlTemplate);
                AddLinks(links, s.Tag, seen, dedupMode);
            }
            if (inlineNodes.Count > 0)
            {
                List<string> distinct = inlineNodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                rawLinks += distinct.Count;
                Trace("  [inline page nodes] " + distinct.Count + " links");
                AddLinks(distinct, "discovered", seen, dedupMode);
            }

            List<Node> all = seen.Values.OrderByDescending(x => x.Score).ToList();
            Console.WriteLine("Total raw links : " + rawLinks);
            Console.WriteLine("Unique nodes    : " + all.Count);

            int testLimit = ClampInt(GetInt(cfg, "testLimit", 400), 1, 10000);
            // WaitHandle.WaitAny() supports at most 64 handles on Windows.
            int testBatch = ClampInt(GetInt(cfg, "testBatchSize", 48), 1, 64);
            int maxPerHost = ClampInt(GetInt(cfg, "maxPerHost", 1), 0, 1000);
            int maxPerSubnet = ClampInt(GetInt(cfg, "maxPerSubnet", 8), 0, 10000);

            // Apply diversity before spending TCP test budget: duplicates rejected later
            // should not consume a test slot in the first place.
            List<Node> scored = Diversify(all.Where(x => x.Score >= minScore).ToList(), maxPerHost, maxPerSubnet);
            List<Node> pool = scored.Take(testLimit).ToList();
            Console.WriteLine("After score >= " + minScore + " : " + scored.Count +
                              " diverse, testing " + pool.Count + " (limit " + testLimit + ")");

            List<Node> picked;
            int reachableCount = 0;
            if (doTest)
            {
                Console.WriteLine("TCP latency test (" + timeout + " ms per node, batch " + testBatch + ")...");
                TestReachability(pool, timeout, testBatch);
                int before = pool.Count;
                picked = pool.Where(x => x.Reachable).ToList();
                reachableCount = picked.Count;
                Console.WriteLine("Reachable       : " + picked.Count + "/" + before);
            }
            else
            {
                picked = new List<Node>(pool);
                reachableCount = picked.Count;
            }

            // Rank: heuristic quality + measured latency (keep source Score intact for reports).
            foreach (Node n in picked) n.RankScore = n.Score + LatencyBonus(n.LatencyMs);
            picked = picked.OrderByDescending(x => x.RankScore)
                           .ThenBy(x => x.LatencyMs < 0 ? int.MaxValue : x.LatencyMs)
                           .ToList();
            int beforeDiversity = picked.Count;
            picked = Diversify(picked, maxPerHost, maxPerSubnet).Take(maxNodes).ToList();
            Console.WriteLine("After diversity : " + picked.Count + " (from " + beforeDiversity + ", maxPerHost=" + maxPerHost + ", maxPerSubnet=" + maxPerSubnet + ")");

            int minFinalNodes = ClampInt(GetInt(cfg, "minFinalNodes", 1), 1, 100);
            if (picked.Count < minFinalNodes)
            {
                Console.WriteLine("No usable nodes (" + picked.Count + " < minFinalNodes=" + minFinalNodes +
                                  "). Keeping last good subscription files and skipping publish.");
                Trace("ABORT: too few nodes; local files untouched.");
                Environment.ExitCode = 1;
                return;
            }

            string joined = string.Join("\r\n", picked.Select(x => x.Link).ToArray()) + "\r\n";
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(joined));

            int clashSkipped = 0;
            string clashYaml = BuildClashYaml(picked, out clashSkipped);
            Console.WriteLine("Clash proxies   : " + (picked.Count - clashSkipped) +
                              (clashSkipped > 0 ? " (skipped " + clashSkipped + " unsupported)" : ""));
            if (GetBool(cfg, "publishClash", true) && clashSkipped >= picked.Count)
            {
                Console.WriteLine("ABORT: no Clash-compatible proxies in the final list. Keeping last good files.");
                Trace("ABORT: zero Clash proxies; subscription not published.");
                Environment.ExitCode = 1;
                return;
            }

            WriteAtomic(Path.Combine(AppDir, "subscription.txt"), b64);
            WriteAtomic(Path.Combine(AppDir, "free_clash.yaml"), clashYaml);
            WriteAtomic(Path.Combine(AppDir, "all_nodes.txt"),
                string.Join("\r\n", all.Select(x => x.Link).ToArray()));

            var sb = new StringBuilder();
            sb.AppendLine("# Generated " + DateTime.UtcNow.ToString("u"));
            sb.AppendLine("# Sources were discovered by active search and date-verified (today/yesterday).");
            sb.AppendLine("# CN ranking is heuristic - NOT verified from mainland China.");
            sb.AppendLine("# rank | score | latency_ms | protocol | host:port | name");
            int rank = 0;
            foreach (Node n in picked)
            {
                rank++;
                string name = (n.Name ?? "").Replace("\r", " ").Replace("\n", " ");
                sb.AppendLine(rank + " | " + n.RankScore + " | " + (n.LatencyMs < 0 ? "-" : n.LatencyMs.ToString()) +
                              " | " + n.Scheme + " | " + n.Host + ":" + n.Port + " | " + name);
            }
            WriteAtomic(Path.Combine(AppDir, "nodes.txt"), sb.ToString());

            var rep = new StringBuilder();
            rep.AppendLine("Generated (UTC): " + DateTime.UtcNow.ToString("u"));
            rep.AppendLine("Discovery engines: " + string.Join(", ", engines));
            rep.AppendLine("Query templates: " + queries.Count + " (date placeholders expanded each run)");
            rep.AppendLine("Dedup mode: " + dedupMode);
            rep.AppendLine("Accepted sources (" + accepted.Count + "):");
            foreach (SourceRecord s in accepted)
                rep.AppendLine("  " + s.Tag + " | verified " + s.LastOk + " | " + s.UrlTemplate);
            rep.AppendLine("Raw links: " + rawLinks);
            rep.AppendLine("Unique nodes: " + all.Count);
            rep.AppendLine("After heuristic filter: " + all.Count(x => x.Score >= minScore));
            rep.AppendLine("Tested pool: " + pool.Count);
            rep.AppendLine("Reachable: " + (doTest ? reachableCount.ToString() : "not tested"));
            rep.AppendLine("Final nodes in subscription: " + picked.Count);
            rep.AppendLine("Clash proxies: " + (picked.Count - clashSkipped) +
                           (clashSkipped > 0 ? " (skipped " + clashSkipped + " unsupported by Clash)" : ""));
            if (picked.Count > 0 && doTest)
            {
                var lat = picked.Where(x => x.LatencyMs >= 0).Select(x => x.LatencyMs).ToList();
                if (lat.Count > 0)
                {
                    lat.Sort();
                    rep.AppendLine("Latency ms: min=" + lat[0] + " median=" + lat[lat.Count / 2] + " max=" + lat[lat.Count - 1]);
                }
            }
            rep.AppendLine("");
            rep.AppendLine("Top 10 ranking (rank | score | latency_ms | protocol | host:port):");
            int topRank = 0;
            foreach (Node n in picked.Take(10))
            {
                topRank++;
                rep.AppendLine("  " + topRank + " | " + n.RankScore + " | " + (n.LatencyMs < 0 ? "-" : n.LatencyMs.ToString()) +
                               " | " + n.Scheme + " | " + n.Host + ":" + n.Port);
            }
            rep.AppendLine("");
            rep.AppendLine("By protocol:");
            foreach (var g in picked.GroupBy(x => x.Scheme).OrderByDescending(g => g.Count()))
                rep.AppendLine("  " + g.Key + ": " + g.Count());
            rep.AppendLine("");
            rep.AppendLine("By source:");
            foreach (var g in all.GroupBy(x => x.Source).OrderByDescending(g => g.Count()))
                rep.AppendLine("  " + g.Key + ": " + g.Count());
            rep.AppendLine("");
            rep.AppendLine("DISCLAIMER: discovery and freshness are automatic, but 'usable in mainland China'");
            rep.AppendLine("is a heuristic (TLS/Reality/WS/CDN preference). No mainland probe is available.");
            rep.AppendLine("Free public nodes are untrusted - never use them for banking or sensitive accounts.");
            WriteAtomic(Path.Combine(AppDir, "report.txt"), rep.ToString());

            Trace("Wrote: subscription.txt, free_clash.yaml, all_nodes.txt, nodes.txt, report.txt, discovered_sources.tsv");
            Trace("Full search trace: " + LogPath);
            if (!Publish(b64, clashYaml, cfg))
            {
                Console.WriteLine("Publish failed - local files updated but this run is marked as failed.");
                Trace("PUBLISH FAILED - see console output for details.");
                Environment.ExitCode = 1;
            }
            Trace("Done.");
        }

        static void AddLinks(List<string> links, string tag, Dictionary<string, Node> seen, string dedupMode)
        {
            foreach (string link in links)
            {
                Node n = ParseLink(link, tag);
                if (n == null) continue;
                n.Score = Score(n);
                string key = DedupKey(n, link, dedupMode);
                Node old;
                if (!seen.TryGetValue(key, out old) || n.Score > old.Score) seen[key] = n;
            }
        }

        // endpoint = one node per host:port (recommended: TCP tests cannot tell variants apart)
        // route    = host:port + SNI + path + Host header + transport (keeps CDN multi-routing)
        // full     = legacy full-configuration key including UUID/password
        static string DedupKey(Node n, string link, string mode)
        {
            string endpoint = n.Scheme + "|" + n.Host.ToLowerInvariant() + ":" + n.Port;
            if (mode == "endpoint") return endpoint;
            if (mode == "route")
            {
                string path = "", header = "";
                try
                {
                    if (link.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
                    {
                        string b = link.Substring(8).Replace('-', '+').Replace('_', '/');
                        while (b.Length % 4 != 0) b += "=";
                        var j = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                            Encoding.UTF8.GetString(Convert.FromBase64String(b)));
                        object v;
                        if (j.TryGetValue("path", out v) && v != null) path = v.ToString();
                        if (j.TryGetValue("host", out v) && v != null) header = v.ToString();
                    }
                    else
                    {
                        int q = link.IndexOf('?');
                        if (q >= 0)
                        {
                            int hash = link.IndexOf('#', q);
                            string qs = hash > q ? link.Substring(q + 1, hash - q - 1) : link.Substring(q + 1);
                            var query = HttpUtility.ParseQueryString(qs);
                            path = query["path"] ?? "";
                            header = query["host"] ?? "";
                        }
                    }
                }
                catch { }
                return endpoint + "|" + (n.Sni ?? "").ToLowerInvariant() + "|" +
                       path.ToLowerInvariant() + "|" + header.ToLowerInvariant() + "|" +
                       (n.Transport ?? "").ToLowerInvariant();
            }
            return endpoint + "|" + (n.Id ?? "").ToLowerInvariant() + "|" +
                   (n.Sni ?? "").ToLowerInvariant() + "|" + (n.Transport ?? "").ToLowerInvariant();
        }

        // ---------------------- ACTIVE SEARCH ----------------------

        static List<Candidate> SearchAll(List<string> engines, List<string> queries,
                                         Dictionary<string, int> health, int cap, int pages)
        {
            var result = new List<Candidate>();

            // Engines that return nothing three runs in a row are temporarily retired.
            // If every engine is retired, give them all one more chance.
            var active = engines.Where(e => !health.ContainsKey(e) || health[e] < 3).ToList();
            foreach (string e in engines)
                if (!active.Contains(e)) Trace("  ENGINE " + e + " temporarily retired (health=" + (health.ContainsKey(e) ? health[e] : 0) + ")");
            if (active.Count == 0)
            {
                Trace("  All engines retired - resetting health and retrying all.");
                foreach (string e in engines) health[e] = 0;
                active = new List<string>(engines);
            }

            foreach (string engine in active)
            {
                int engineFound = 0;
                bool engineTransient = false;
                Trace("  ENGINE " + engine + " START  queries=" + queries.Count);
                foreach (string qt in queries)
                {
                    string query = qt.Replace("{ISO}", DateTime.Today.ToString("yyyy-MM-dd"))
                                     .Replace("{CN}", DateTime.Today.ToString("yyyy年M月d日"))
                                     .Replace("{COMPACT}", DateTime.Today.ToString("yyyyMMdd"));
                    for (int page = 0; page < pages; page++)
                    {
                        string url = SearchUrl(engine, query, page);
                        if (url == "") { Trace("    unsupported engine: " + engine); break; }
                        Trace("    QUERY [" + query + "] page " + (page + 1));
                        Trace("      GET " + url);
                        string html = Fetch(url);
                        Trace("      HTTP " + lastFetchStatus + "  " + lastFetchBytes + " chars" +
                              (lastFetchError.Length > 0 ? "  ERR=" + lastFetchError : ""));
                        if (string.IsNullOrEmpty(html))
                        {
                            // A rate limit / budget cutoff / network error is not evidence that
                            // the engine has stopped working. Do not poison persisted health.
                            if (lastFetchTransient) engineTransient = true;
                            Trace("      -> no body, skipped" + (engineTransient ? " (transient)" : ""));
                            break;
                        }
                        List<Candidate> found = ParseResults(engine, html);
                        Trace("      -> " + found.Count + " result(s)");
                        foreach (Candidate c in found)
                            Trace("         + " + c.Url + (c.DateHint.HasValue ? "  [date=" + c.DateHint.Value.ToString("yyyy-MM-dd") + "]" : ""));
                        engineFound += found.Count;
                        result.AddRange(found);
                        if (found.Count == 0) break;
                    }
                }
                Trace("  ENGINE " + engine + " DONE  total=" + engineFound);
                if (!engineTransient)
                    health[engine] = engineFound == 0 ? (health.ContainsKey(engine) ? health[engine] + 1 : 1) : 0;
                else
                    Trace("  ENGINE " + engine + " health unchanged (transient/budget)");
            }
            foreach (Candidate c in result) c.Score = ScoreCandidate(c);
            return result.OrderByDescending(x => x.Score).Take(cap).ToList();
        }

        static string SearchUrl(string engine, string query, int page)
        {
            string q = HttpUtility.UrlEncode(query);
            switch (engine)
            {
                case "ddg":
                    return "https://html.duckduckgo.com/html/?q=" + q + (page > 0 ? "&s=" + (page * 30) : "");
                case "bing":
                    return "https://www.bing.com/search?q=" + q + "&count=30" + (page > 0 ? "&first=" + (page * 10 + 1) : "");
                case "google":
                    return "https://www.google.com/search?q=" + q + "&num=30" + (page > 0 ? "&start=" + (page * 10) : "");
                case "github":
                    return "https://api.github.com/search/repositories?q=" + q + "&sort=updated&order=desc&per_page=30&page=" + (page + 1);
                default: return "";
            }
        }

        static List<Candidate> ParseResults(string engine, string html)
        {
            var list = new List<Candidate>();
            if (engine == "github")
            {
                try
                {
                    var ser = new JavaScriptSerializer();
                    var root = ser.Deserialize<Dictionary<string, object>>(html);
                    object items;
                    if (root != null && root.TryGetValue("items", out items) && items is IEnumerable)
                    {
                        foreach (object item in (IEnumerable)items)
                        {
                            var d = item as Dictionary<string, object>;
                            if (d == null) continue;
                            string url = ObjStr(d, "html_url");
                            if (url == "") continue;
                            DateTime hint;
                            // GitHub timestamps carry "Z". Parse them explicitly as UTC and
                            // convert once, so different runner time zones behave the same.
                            DateTime.TryParse(ObjStr(d, "pushed_at"), CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal | DateTimeStyles.RoundtripKind,
                                out hint);
                            if (hint != DateTime.MinValue) hint = hint.ToLocalTime();
                            list.Add(new Candidate {
                                Url = url,
                                Title = ObjStr(d, "full_name"),
                                Snippet = ObjStr(d, "description"),
                                Engine = engine,
                                DateHint = hint == DateTime.MinValue ? (DateTime?)null : hint
                            });
                        }
                    }
                }
                catch { }
                return list;
            }

            if (engine == "ddg")
            {
                MatchCollection anchors = Regex.Matches(html, "(?is)<a[^>]*class=\"result__a\"[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>");
                MatchCollection snips = Regex.Matches(html, "(?is)<a[^>]*class=\"result__snippet\"[^>]*>(.*?)</a>");
                for (int i = 0; i < anchors.Count; i++)
                {
                    string href = DecodeRedirect(anchors[i].Groups[1].Value);
                    if (href == "") continue;
                    string snip = i < snips.Count ? Strip(snips[i].Groups[1].Value) : "";
                    list.Add(new Candidate { Url = href, Title = Strip(anchors[i].Groups[2].Value), Snippet = snip, Engine = engine });
                }
                return list;
            }

            if (engine == "bing")
            {
                foreach (Match block in Regex.Matches(html, "(?is)<li class=\"b_algo\".*?</li>"))
                {
                    Match a = Regex.Match(block.Value, "(?is)<h2[^>]*>\\s*<a[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>");
                    if (!a.Success) continue;
                    string href = DecodeRedirect(a.Groups[1].Value);
                    if (href == "") continue;
                    Match p = Regex.Match(block.Value, "(?is)<p[^>]*>(.*?)</p>");
                    list.Add(new Candidate {
                        Url = href,
                        Title = Strip(a.Groups[2].Value),
                        Snippet = p.Success ? Strip(p.Groups[1].Value) : "",
                        Engine = engine
                    });
                }
                return list;
            }

            if (engine == "google")
            {
                foreach (Match a in Regex.Matches(html, "(?is)<a[^>]+href=\"([^\"]+)\"[^>]*>(.*?)</a>"))
                {
                    string href = DecodeRedirect(a.Groups[1].Value);
                    if (href == "" || href.StartsWith("https://www.google.")) continue;
                    string title = Strip(a.Groups[2].Value);
                    if (title.Length < 8) continue;
                    list.Add(new Candidate { Url = href, Title = title, Engine = engine });
                }
            }
            return list;
        }

        static string DecodeRedirect(string href)
        {
            string h = HttpUtility.HtmlDecode(href ?? "").Trim();
            if (h.StartsWith("//")) h = "https:" + h;
            if (h.Contains("uddg="))
            {
                Match m = Regex.Match(h, "[?&]uddg=([^&]+)");
                if (m.Success) return HttpUtility.UrlDecode(m.Groups[1].Value);
            }
            Match g = Regex.Match(h, "[?&]q=([^&]+)");
            if (h.Contains("/url?") && g.Success) return HttpUtility.UrlDecode(g.Groups[1].Value);
            Match b = Regex.Match(h, "[?&]u=a1([A-Za-z0-9_-]+)");
            if (b.Success)
            {
                try
                {
                    string s = b.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                    while (s.Length % 4 != 0) s += "=";
                    return Encoding.UTF8.GetString(Convert.FromBase64String(s));
                }
                catch { }
            }
            if (h.StartsWith("http://") || h.StartsWith("https://")) return h;
            return "";
        }

        static string Strip(string html)
        {
            string s = Regex.Replace(html ?? "", "(?is)<(script|style).*?</\\1>", " ");
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = HttpUtility.HtmlDecode(s);
            s = Regex.Replace(s, "\\s+", " ").Trim();
            return s.Length > 240 ? s.Substring(0, 240) : s;
        }

        static int ScoreCandidate(Candidate c)
        {
            int s = 0;
            string t = (c.Title + " " + c.Snippet + " " + c.Url).ToLowerInvariant();
            if (t.Contains("免费") || t.Contains("free")) s += 3;
            if (t.Contains("订阅") || t.Contains("subscription") || t.Contains("sub")) s += 3;
            if (t.Contains("每日") || t.Contains("每天") || t.Contains("daily") || t.Contains("updated")) s += 3;
            if (t.Contains("更新") || t.Contains("今日") || t.Contains("today") || t.Contains("latest")) s += 3;
            if (t.Contains("v2ray") || t.Contains("vless") || t.Contains("vmess") || t.Contains("节点") || t.Contains("node")) s += 2;
            if (t.Contains("github") || t.Contains("raw.githubusercontent")) s += 1;
            if (c.DateHint.HasValue && IsFreshDate(c.DateHint.Value)) s += 5;
            if (Host(c.Url).EndsWith("github.io")) s += 1;
            string[] junk = { "wikipedia.org", "youtube.com", "bing.com", "google.com", "duckduckgo.com", "microsoft.com", "stackoverflow.com" };
            foreach (string j in junk) if (t.Contains(j)) s -= 8;
            return s;
        }

        // ---------------------- PAGE INSPECTION ----------------------

        static PageInfo InspectPage(Candidate c)
        {
            var info = new PageInfo();
            string html = Fetch(c.Url);
            if (string.IsNullOrEmpty(html)) return info;

            // GitHub repo pages: also try raw README, which carries the date and raw links.
            if (c.Url.StartsWith("https://github.com/"))
            {
                string repoPath = c.Url.Substring("https://github.com/".Length).Trim('/');
                foreach (string branch in new string[] { "main", "master" })
                {
                    string raw = "https://raw.githubusercontent.com/" + repoPath + "/" + branch + "/README.md";
                    string readme = Fetch(raw);
                    if (!string.IsNullOrEmpty(readme)) { html += "\n" + readme; break; }
                }
                AddGitHubTreeFiles(repoPath, info.Links);
            }

            info.Date = FindNewestDate(html);

            // Absolute URLs found anywhere in the page/scripts.
            foreach (Match m in Regex.Matches(html, "(?i)https?://[^\\s\"'<>\\\\]+"))
            {
                string u = HttpUtility.HtmlDecode(m.Value).TrimEnd(',', ')', ';', '.');
                if (u.Length > 8) info.Links.Add(u);
            }

            // Relative <a href> links, resolved against the page URL.
            foreach (Match m in Regex.Matches(html, "(?is)<a[^>]+href\\s*=\\s*[\"']([^\"']+)[\"']"))
            {
                string abs = ToAbsolute(c.Url, HttpUtility.HtmlDecode(m.Groups[1].Value).Trim());
                if (abs.Length > 8) info.Links.Add(abs);
            }

            info.Nodes.AddRange(ExtractLinks(html));
            info.Nodes.AddRange(ExtractFromYaml(html));
            return info;
        }

        static string ToAbsolute(string baseUrl, string href)
        {
            if (string.IsNullOrEmpty(href)) return "";
            string h = href.Trim();
            if (h.StartsWith("#") || h.StartsWith("javascript:") || h.StartsWith("mailto:") ||
                h.StartsWith("data:") || h.StartsWith("tel:")) return "";
            if (h.StartsWith("//")) return "https:" + h;
            if (h.StartsWith("http://") || h.StartsWith("https://")) return h;
            try { return new Uri(new Uri(baseUrl), h).ToString(); }
            catch { return ""; }
        }

        static void AddGitHubTreeFiles(string repoPath, List<string> links)
        {
            string[] parts = repoPath.Split('/');
            if (parts.Length < 2) return;
            string owner = parts[0], repo = parts[1];
            int addedTotal = 0;
            foreach (string branch in new string[] { "main", "master" })
            {
                string api = "https://api.github.com/repos/" + owner + "/" + repo + "/git/trees/" + branch + "?recursive=1";
                string json = Fetch(api);
                if (string.IsNullOrEmpty(json) || json.IndexOf("\"tree\"", StringComparison.Ordinal) < 0) continue;
                try
                {
                    var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                    object tree;
                    if (root == null || !root.TryGetValue("tree", out tree) || !(tree is IEnumerable)) continue;
                    int added = 0;
                    foreach (object o in (IEnumerable)tree)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        string path = ObjStr(d, "path");
                        if (!LooksLikeNodeFile(path)) continue;
                        links.Add("https://raw.githubusercontent.com/" + owner + "/" + repo + "/" + branch + "/" + path);
                        if (++added >= 10) break;
                    }
                    addedTotal += added;
                }
                catch { }
                if (addedTotal > 0) return; // main had no node files: give master a chance
            }
        }

        static bool LooksLikeNodeFile(string path)
        {
            string p = (path ?? "").ToLowerInvariant();
            if (p.EndsWith(".md") || p.EndsWith(".json") || p.EndsWith(".js") || p.EndsWith(".html") ||
                p.EndsWith(".css") || p.EndsWith(".png") || p.EndsWith(".jpg")) return false;
            if (p.Contains("_config") || p.Contains(".pre-commit") || p.Contains("/themes/") ||
                p.Contains("llms") || p.Contains("robots") || p.Contains("sitemap") ||
                p.Contains("readme") || p.Contains("license")) return false;
            bool isSub = p.EndsWith(".txt") || p.EndsWith(".yaml") || p.EndsWith(".yml") ||
                         p == "sub" || p.EndsWith("/sub");
            if (!isSub) return false;
            return p.Contains("node") || p.Contains("v2ray") || p.Contains("sub") ||
                   p.Contains("clash") || p.Contains("proxy") || p.Contains("config");
        }

        static DateTime? ParseDateParts(int y, int mo, int d)
        {
            DateTime dt;
            if (mo < 1 || mo > 12 || d < 1 || d > 31) return null;
            if (!DateTime.TryParse(y + "-" + mo + "-" + d, out dt)) return null;
            return IsFreshDate(dt) ? (DateTime?)dt : null;
        }

        static DateTime? FindNewestDate(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            DateTime best = DateTime.MinValue;
            int year = DateTime.Today.Year;

            // Full dates use year/month/day order except the US-style MM-DD-YYYY form.
            // Every full date is masked before short dates are considered, so an old
            // "2025-11-29" or "11-29-2025" can never be re-inferred as today.
            string[] fullPatterns = new string[] {
                "(?<!\\d)(20\\d{2})[-/.](\\d{1,2})[-/.](\\d{1,2})(?!\\d)",
                "(20\\d{2})年(\\d{1,2})月(\\d{1,2})日(?!\\d)",
                "(?<!\\d)(20\\d{2})(\\d{2})(\\d{2})(?!\\d)",
                "(?<!\\d)(\\d{1,2})[-/](\\d{1,2})[-/](20\\d{2})(?!\\d)"
            };
            string[] shortPatterns = new string[] {
                "(?<!\\d)(\\d{1,2})月(\\d{1,2})日(?!\\d)",
                "(?<!\\d)(\\d{1,2})[-/](\\d{1,2})(?!\\d)"
            };
            string work = text;
            foreach (string pat in fullPatterns)
                work = Regex.Replace(work, pat, m => new string(' ', m.Length));

            for (int pi = 0; pi < fullPatterns.Length; pi++)
            {
                foreach (Match m in Regex.Matches(text, fullPatterns[pi]))
                {
                    int a, b, c;
                    if (!int.TryParse(m.Groups[1].Value, out a) ||
                        !int.TryParse(m.Groups[2].Value, out b) ||
                        !int.TryParse(m.Groups[3].Value, out c)) continue;
                    DateTime? found = pi == 3 ? ParseDateParts(c, a, b) : ParseDateParts(a, b, c);
                    if (found.HasValue && found.Value > best) best = found.Value;
                }
            }
            foreach (string pat in shortPatterns)
            {
                foreach (Match m in Regex.Matches(work, pat))
                {
                    int mo, d;
                    if (!int.TryParse(m.Groups[1].Value, out mo) || !int.TryParse(m.Groups[2].Value, out d)) continue;
                    DateTime? found = ParseDateParts(year, mo, d);
                    if (!found.HasValue) found = ParseDateParts(year - 1, mo, d);
                    if (found.HasValue && found.Value > best) best = found.Value;
                }
            }
            return best == DateTime.MinValue ? (DateTime?)null : best;
        }

        static List<string> PickSubscriptionLinks(List<string> links)
        {
            var good = links.Where(x => LooksLikeSubscription(x))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .OrderBy(x => SubscriptionRank(x))
                            .ThenBy(x => x.Length)
                            .Take(4)
                            .ToList();
            return good;
        }

        static int SubscriptionRank(string url)
        {
            string u = CleanUrl(url);
            if (u.EndsWith(".txt") || u.EndsWith("/sub") || u.EndsWith("/sub.txt")) return 0;
            if (u.Contains("v2ray") || u.Contains("node") || u.Contains("sub")) return 1;
            if (u.EndsWith(".yaml") || u.EndsWith(".yml")) return 2;
            return 3;
        }

        static string CleanUrl(string url)
        {
            string u = (url ?? "").ToLowerInvariant();
            int q = u.IndexOf('?'); if (q >= 0) u = u.Substring(0, q);
            int h = u.IndexOf('#'); if (h >= 0) u = u.Substring(0, h);
            return u.TrimEnd('/');
        }

        static bool LooksLikeSubscription(string url)
        {
            string u = CleanUrl(url);
            if (!u.StartsWith("http")) return false;
            if (Regex.IsMatch(u, "\\.(png|jpe?g|gif|svg|css|js|ico|webp|woff2?)$")) return false;
            if (u.Contains("github.com/") && !u.Contains("raw.githubusercontent.com") && !u.Contains("/raw/")) return false;
            if (u.Contains("_config") || u.Contains(".pre-commit") || u.Contains("/themes/") ||
                u.Contains("llms.txt") || u.Contains("robots.txt") || u.Contains("sitemap") ||
                u.Contains("readme") || u.Contains("license") || u.Contains("package.json")) return false;
            if (u.EndsWith(".txt") || u.EndsWith(".yaml") || u.EndsWith(".yml")) return true;
            if (u.EndsWith("/sub") || u.Contains("/subscription") || u.Contains("nodesub") ||
                u.Contains("radarhub.top") || u.Contains("sub.txt") ||
                (u.Contains("raw.githubusercontent.com") &&
                 (u.Contains("v2ray") || u.Contains("node") || u.EndsWith("/sub")))) return true;
            return false;
        }

        static bool IsJunkSourceUrl(string url)
        {
            string u = CleanUrl(url);
            return u.Contains("_config") || u.Contains(".pre-commit") || u.Contains("/themes/") ||
                   u.Contains("llms.txt") || u.Contains("robots.txt") || u.Contains("sitemap") ||
                   u.Contains("readme") || u.Contains("license") || u.Contains("package.json");
        }

        // ---------------------- ADAPTATION: dated URL templates ----------------------

        // Template the date that is actually present in the URL, not the date of the
        // page that happened to link to it. Otherwise old URLs stay frozen forever.
        static string GeneralizeUrl(string url, DateTime observed)
        {
            DateTime d = ExtractDateFromUrl(url) ?? observed;
            string s = url;
            s = s.Replace(d.ToString("yyyyMMdd"), "{DATE_COMPACT}");
            s = s.Replace(d.ToString("yyyy-MM-dd"), "{DATE}");
            s = s.Replace(d.ToString("yyyy/MM/dd"), "{YEAR}/{MONTH}/{DAY}");
            s = s.Replace(d.ToString("yyyy.MM.dd"), "{YEAR}.{MONTH}.{DAY}");
            s = s.Replace("/" + d.Year.ToString("D4") + "/", "/{YEAR}/");
            s = s.Replace("/" + d.Month.ToString("D2") + "/", "/{MONTH}/");
            s = s.Replace("/" + d.Month.ToString() + "/", "/{MONTH1}/"); // preserve /1/ style
            // Day embedded in a path segment or filename, e.g. /2026/11/sub-29.txt.
            // Preserve padding: /sub-9.txt must resolve back to /sub-9.txt, not /sub-09.txt.
            // {DAY} is the zero-padded form, {DAY1} is the unpadded form.
            s = Regex.Replace(s, "(?<=[/\\-_.])" + d.Day.ToString("D2") + "(?=[/\\-_.?&#]|$)", "{DAY}");
            s = Regex.Replace(s, "(?<=[/\\-_.])" + d.Day.ToString() + "(?=[/\\-_.?&#]|$)", "{DAY1}");
            return s;
        }

        static DateTime? ExtractDateFromUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return null;
            string[] patterns = new string[] {
                "(?<!\\d)(20\\d{2})[-/.](\\d{1,2})[-/.](\\d{1,2})(?!\\d)",
                "(?<!\\d)(20\\d{2})(\\d{2})(\\d{2})(?!\\d)",
                "(?<!\\d)(\\d{1,2})月(\\d{1,2})日(?!\\d)"
            };
            DateTime best = DateTime.MinValue;
            foreach (string pat in patterns)
            {
                foreach (Match m in Regex.Matches(url, pat))
                {
                    DateTime? found;
                    if (m.Groups.Count >= 4)
                    {
                        int y, mo, d;
                        found = int.TryParse(m.Groups[1].Value, out y) && int.TryParse(m.Groups[2].Value, out mo) &&
                                int.TryParse(m.Groups[3].Value, out d)
                            ? ParseDateParts(y, mo, d) : null;
                    }
                    else
                    {
                        int mo, d;
                        found = int.TryParse(m.Groups[1].Value, out mo) && int.TryParse(m.Groups[2].Value, out d)
                            ? (ParseDateParts(DateTime.Today.Year, mo, d) ?? ParseDateParts(DateTime.Today.Year - 1, mo, d))
                            : null;
                    }
                    // For URL templating, allow any plausible date, not only today/yesterday.
                    if (!found.HasValue && m.Groups.Count >= 4)
                    {
                        int y, mo, d;
                        if (int.TryParse(m.Groups[1].Value, out y) && int.TryParse(m.Groups[2].Value, out mo) &&
                            int.TryParse(m.Groups[3].Value, out d))
                        {
                            DateTime dt;
                            if (DateTime.TryParse(y + "-" + mo + "-" + d, out dt)) found = dt;
                        }
                    }
                    if (found.HasValue && found.Value > best) best = found.Value;
                }
            }
            return best == DateTime.MinValue ? (DateTime?)null : best;
        }

        static string ResolveUrl(string template, DateTime d)
        {
            string s = template.Replace("{YEAR}", d.Year.ToString("D4"))
                               .Replace("{MONTH1}", d.Month.ToString())
                               .Replace("{MONTH}", d.Month.ToString("D2"))
                               .Replace("{DAY1}", d.Day.ToString())
                               .Replace("{DAY}", d.Day.ToString("D2"))
                               .Replace("{DATE}", d.ToString("yyyy-MM-dd"))
                               .Replace("{DATE_COMPACT}", d.ToString("yyyyMMdd"));
            // Never fetch a URL with unresolved template placeholders.
            return Regex.IsMatch(s, "\\{(YEAR|MONTH1|MONTH|DAY1|DAY|DATE|DATE_COMPACT)\\}") ? "" : s;
        }

        static string FetchAnyDate(string template)
        {
            if (string.IsNullOrWhiteSpace(template)) return "";
            DateTime? embedded = ExtractDateFromUrl(template);
            if (embedded.HasValue && !IsFreshDate(embedded.Value)) return "";
            if (!template.Contains("{")) return Fetch(template);
            foreach (DateTime d in new DateTime[] { DateTime.Today, DateTime.Today.AddDays(-1) })
            {
                string r = Fetch(ResolveUrl(template, d));
                if (!string.IsNullOrEmpty(r)) return r;
            }
            return "";
        }

        static bool IsFresh(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            foreach (DateTime d in new DateTime[] { DateTime.Today, DateTime.Today.AddDays(-1) })
            {
                string[] tokens = new string[] {
                    d.ToString("yyyy-MM-dd"), d.ToString("yyyy/MM/dd"), d.ToString("yyyy.MM.dd"),
                    d.ToString("yyyy年M月d日"), d.ToString("yyyyMMdd"), d.ToString("MM-dd"), d.ToString("M月d日")
                };
                foreach (string t in tokens)
                    if (text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        static bool IsFreshDate(DateTime d)
        {
            DateTime today = DateTime.Today;
            return d.Date == today || d.Date == today.AddDays(-1);
        }

        // ---------------------- PERSISTENT SOURCE CACHE ----------------------

        static Dictionary<string, int> LoadEngineHealth(string path)
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        string[] p = line.Split('\t');
                        if (p.Length == 2)
                        {
                            int n; int.TryParse(p[1], out n);
                            d[p[0].Trim()] = n;
                        }
                    }
            }
            catch { }
            return d;
        }

        static void SaveEngineHealth(string path, Dictionary<string, int> health)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var kv in health) sb.AppendLine(kv.Key + "\t" + kv.Value);
                WriteAtomic(path, sb.ToString());
            }
            catch { }
        }

        static void SaveSources(string path, List<SourceRecord> sources)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# urlTemplate <TAB> tag <TAB> proofUrl <TAB> lastOk <TAB> consecutiveFails");
            foreach (SourceRecord s in sources)
                sb.AppendLine(string.Join("\t", new string[] {
                    TsvSafe(s.UrlTemplate), TsvSafe(s.Tag), TsvSafe(s.Proof), TsvSafe(s.LastOk), s.Fails.ToString()
                }));
            WriteAtomic(path, sb.ToString());
        }

        // ---------------------- NETWORK / PARSING ----------------------

        static Dictionary<string, object> LoadConfig(string path)
        {
            var ser = new JavaScriptSerializer();
            if (!File.Exists(path))
            {
                var d = new Dictionary<string, object>();
                d["githubToken"] = "";
                d["gistId"] = "";
                d["gistPublic"] = true;
                d["gistDescription"] = "Auto-discovered free V2Ray subscription (daily refreshed)";
                d["publishTarget"] = "repo";
                d["publishClash"] = true;
                d["repoOwner"] = "cheney-hub";
                d["repoName"] = "free-clash";
                d["repoBranch"] = "main";
                d["repoPath"] = "subscription.txt";
                d["repoClashPath"] = "free_clash.yaml";
                d["repoMessage"] = "Update subscription {date}";
                d["maxNodes"] = 200;
                d["dedupMode"] = "endpoint";
                d["minScore"] = 5;
                d["tcpTimeoutMs"] = 2500;
                d["enableTcpTest"] = true;
                d["enableDiscovery"] = true;
                d["maxCandidates"] = 40;
                d["searchPages"] = 2;
                d["testLimit"] = 400;
                d["maxPerHost"] = 1;
                d["maxPerSubnet"] = 8;
                d["requirePublish"] = true;
                d["includeThirdPartyMirrors"] = false;
                d["maxFetchRequests"] = 1200;
                d["runDeadlineMinutes"] = 40;
                d["releaseTag"] = "v2026.11.28";
                d["releaseAssetName"] = "V2RaySubUpdater_20261128.zip";
                d["engines"] = new List<string>(Engines);
                d["queries"] = new List<string>(QueryTemplates);
                File.WriteAllText(path, ser.Serialize(d), new UTF8Encoding(false));
                Console.WriteLine("Created config.json - add a GitHub token there to publish updates.");
                return d;
            }
            try { return ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(path, Encoding.UTF8)); }
            catch { Console.WriteLine("Config error: invalid JSON in config.json (using safe defaults; token was NOT printed)."); return new Dictionary<string, object>(); }
        }

        // Small helpers shared by discovery, output and publishing.
        static int ClampInt(int value, int min, int max) { return value < min ? min : (value > max ? max : value); }

        // Token for discovery only. Never prompt here: discovery must be non-interactive.
        static string ReadApiToken(Dictionary<string, object> cfg)
        {
            foreach (string name in new string[] { "GITHUB_TOKEN", "V2RAY_GITHUB_TOKEN" })
            {
                string env = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
                if (env.Length > 0) return env;
            }
            return cfg == null ? "" : GetStr(cfg, "githubToken", "").Trim();
        }

        static int CountClashProxies(string yaml)
        {
            if (string.IsNullOrWhiteSpace(yaml)) return 0;
            bool inProxies = false;
            int count = 0;
            foreach (string raw in yaml.Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("proxies:", StringComparison.OrdinalIgnoreCase)) { inProxies = true; continue; }
                if (inProxies && (line.StartsWith("proxy-groups:", StringComparison.OrdinalIgnoreCase) ||
                                  line.StartsWith("rules:", StringComparison.OrdinalIgnoreCase))) break;
                if (inProxies && Regex.IsMatch(line, @"^-\s*(\{|name:)")) count++;
            }
            return count;
        }

        static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            s = Regex.Replace(s, @"github_pat_[A-Za-z0-9_]+|gh[pousr]_[A-Za-z0-9_]{20,}", "<redacted>", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"(?i)([?&](?:token|key|access_token|password|secret|sig|pwd|auth)=)[^&#\s]+", "$1<redacted>");
            s = Regex.Replace(s, @"(?i)(Bearer\s+)[A-Za-z0-9_\-\.]+", "$1<redacted>");
            if (CurrentApiToken.Length > 0) s = s.Replace(CurrentApiToken, "<redacted>");
            return s;
        }

        static string TsvSafe(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return Regex.Replace(s, "[\\r\\n\\t]+", " ").Trim();
        }

        static string Base64UrlDecode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string t = s.Replace('-', '+').Replace('_', '/');
            while (t.Length % 4 != 0) t += "=";
            return Encoding.UTF8.GetString(Convert.FromBase64String(t));
        }

        static bool ValidateSubscriptionText(string text, out int linkCount)
        {
            linkCount = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string decoded;
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(text.Trim()));
            }
            catch { return false; }
            foreach (string line in decoded.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string l = line.Trim();
                if (Regex.IsMatch(l, "^(vmess|vless|trojan|ss|ssr|hysteria2|hy2|tuic)://", RegexOptions.IgnoreCase)) linkCount++;
            }
            return linkCount > 0;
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
        static List<string> GetList(Dictionary<string, object> d, string k, List<string> def)
        {
            object v;
            if (d == null || !d.TryGetValue(k, out v) || v == null) return def;
            var list = new List<string>();
            if (v is string)
            {
                foreach (string p in ((string)v).Split(','))
                    if (!string.IsNullOrWhiteSpace(p)) list.Add(p.Trim());
            }
            else if (v is IEnumerable)
            {
                foreach (object x in (IEnumerable)v)
                    if (x != null && !string.IsNullOrWhiteSpace(x.ToString())) list.Add(x.ToString().Trim());
            }
            return list.Count > 0 ? list : def;
        }
        static string ObjStr(Dictionary<string, object> d, string k)
        {
            object v; if (d != null && d.TryGetValue(k, out v) && v != null) return v.ToString(); return "";
        }
        static int ObjInt(Dictionary<string, object> d, string k)
        {
            int i; int.TryParse(ObjStr(d, k), out i); return i;
        }

        static void Trace(string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + Sanitize(msg ?? "");
            Console.WriteLine(line);
            try { File.AppendAllText(LogPath, line + "\r\n", new UTF8Encoding(false)); }
            catch { }
        }

        // Write via a temporary file so a crash never leaves a truncated subscription.
        static void WriteAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            string backup = path + ".bak";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            bool hadBackup = false;
            if (File.Exists(path))
            {
                if (File.Exists(backup)) { try { File.Delete(backup); } catch { } }
                File.Move(path, backup);
                hadBackup = true;
            }
            try
            {
                File.Move(tmp, path);
            }
            catch
            {
                // The old file is still the only good copy until the move succeeds.
                if (hadBackup)
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { }
                    try { File.Move(backup, path); } catch { }
                }
                throw;
            }
            if (hadBackup) { try { File.Delete(backup); } catch { } }
        }

        static string Host(string url)
        {
            try { return new Uri(url).Host; }
            catch { return "unknown"; }
        }

        static string TagFromHost(string url)
        {
            string h = Host(url).ToLowerInvariant();
            if (h.StartsWith("www.")) h = h.Substring(4);
            if (h.Contains("githubusercontent") || h.EndsWith(".github.io") || h == "github.com") return "github";
            int i = h.LastIndexOf('.');
            return i > 0 ? h.Substring(0, i) : h;
        }

        static List<string> FindDateLinkedPages(List<string> links, DateTime observed)
        {
            var res = new List<string>();
            string[] tokens = new string[] {
                observed.ToString("yyyy-MM-dd"), observed.ToString("yyyy/MM/dd"), observed.ToString("yyyy.MM.dd"),
                observed.ToString("yyyy年M月d日"), observed.ToString("yyyyMMdd")
            };
            foreach (string l in links)
            {
                if (!l.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string t in tokens)
                    if (l.Contains(t)) { res.Add(l); break; }
            }
            return res.Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToList();
        }

        // Reject non-web schemes and private/loopback/link-local destinations (SSRF hardening).
        static bool IsSafeIp(IPAddress ip)
        {
            if (ip == null) return false;
            if (ip.IsIPv4MappedToIPv6) return IsSafeIp(ip.MapToIPv4());
            if (IPAddress.IsLoopback(ip)) return false;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224) return false;
                if (b[0] == 169 && b[1] == 254) return false;              // link-local / metadata
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false; // RFC1918
                if (b[0] == 192 && b[1] == 168) return false;              // RFC1918
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // CGNAT
                if (b[0] == 198 && b[1] >= 18 && b[1] <= 19) return false;  // benchmarking
                if ((b[0] == 192 && b[1] == 0 && b[2] == 0) ||
                    (b[0] == 192 && b[1] == 0 && b[2] == 2) ||
                    (b[0] == 198 && b[1] == 51 && b[2] == 100) ||
                    (b[0] == 203 && b[1] == 0 && b[2] == 113)) return false; // documentation
                return true;
            }
            byte[] v6 = ip.GetAddressBytes();
            if (v6.Length != 16) return false;
            bool allZero = true;
            for (int i = 0; i < 16; i++) if (v6[i] != 0) { allZero = false; break; }
            if (allZero) return false;                                  // ::
            if ((v6[0] & 0xfe) == 0xfc) return false;                  // ULA fc00::/7
            if ((v6[0] & 0xfe) == 0xfe) return false;                  // link-local/multicast
            // IPv4-compatible IPv6 (::a.b.c.d) can alias private IPv4 ranges.
            bool compat = true;
            for (int i = 0; i < 12; i++) if (v6[i] != 0) { compat = false; break; }
            if (compat)
            {
                var mapped = new IPAddress(new byte[] { v6[12], v6[13], v6[14], v6[15] });
                return IsSafeIp(mapped);
            }
            // NAT64 well-known prefix 64:ff9b::/96 and local-use 64:ff9b:1::/48 can
            // encode a private IPv4 destination; reject the whole prefix.
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b) return false;
            return true;
        }

        static IPAddress[] ResolveSafeIps(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return null;
            IPAddress literal;
            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out literal))
            {
                addresses = new IPAddress[] { literal };
            }
            else
            {
                try { addresses = Dns.GetHostAddresses(host); }
                catch { return null; }
            }
            if (addresses == null || addresses.Length == 0) return null;
            // Strict: a single private A record must not slip through beside a public one.
            foreach (IPAddress ip in addresses) if (!IsSafeIp(ip)) return null;
            return addresses;
        }

        static bool IsSafeFetchUrl(string url)
        {
            Uri u;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out u)) return false;
            if (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(u.UserInfo)) return false;
            return ResolveSafeIps(u.IdnHost) != null;
        }

        static string Fetch(string url)
        {
            lastFetchStatus = "";
            lastFetchError = "";
            lastFetchBytes = 0;
            lastFetchTransient = false;
            string current = url;
            const int maxChars = 5000000; // 5 MB cap for untrusted pages
            for (int hop = 0; hop < 5; hop++)
            {
                if (!IsSafeFetchUrl(current))
                {
                    lastFetchStatus = "BLOCKED";
                    lastFetchError = "unsafe or private destination";
                    return "";
                }
                fetchCount++;
                long elapsed = (uint)(Environment.TickCount - runStartMs);
                if (fetchCount > maxFetchRequests || elapsed > runDeadlineMs)
                {
                    lastFetchStatus = "BUDGET";
                    lastFetchError = "request budget or run deadline reached";
                    lastFetchTransient = true;
                    return "";
                }
                Uri parsed;
                bool gitHubApi = Uri.TryCreate(current, UriKind.Absolute, out parsed) &&
                                 parsed.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);
                int attempts = 0;
                while (true)
                {
                    // Retries are real HTTP requests: count them against the same budget.
                    if (attempts > 0)
                    {
                        fetchCount++;
                        long retryElapsed = (uint)(Environment.TickCount - runStartMs);
                        if (fetchCount > maxFetchRequests || retryElapsed > runDeadlineMs)
                        {
                            lastFetchStatus = "BUDGET";
                            lastFetchError = "request budget or run deadline reached";
                            lastFetchTransient = true;
                            return "";
                        }
                    }
                    try
                    {
                        var req = (HttpWebRequest)WebRequest.Create(current);
                        req.UserAgent = UserAgents[(Interlocked.Increment(ref uaIndex) - 1) % UserAgents.Length];
                        req.Accept = gitHubApi
                            ? "application/vnd.github+json, application/json;q=0.9, */*;q=0.8"
                            : "text/html,application/xhtml+xml,application/json;q=0.9,*/*;q=0.8";
                        if (gitHubApi)
                        {
                            req.Headers["X-GitHub-Api-Version"] = "2022-11-28";
                            if (CurrentApiToken.Length > 0)
                                req.Headers["Authorization"] = "Bearer " + CurrentApiToken;
                        }
                        req.Timeout = 15000;
                        req.ReadWriteTimeout = 15000;
                        req.AllowAutoRedirect = false; // redirects are re-validated manually
                        req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        {
                            int code = (int)resp.StatusCode;
                            string location = resp.Headers["Location"];
                            if (code >= 300 && code < 400 && !string.IsNullOrEmpty(location))
                            {
                                current = ToAbsolute(current, HttpUtility.HtmlDecode(location));
                                break; // follow redirect with re-validation
                            }
                            lastFetchStatus = code.ToString();
                            var sb = new StringBuilder();
                            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8, true))
                            {
                                char[] buf = new char[8192];
                                while (sb.Length < maxChars)
                                {
                                    int n = sr.Read(buf, 0, Math.Min(buf.Length, maxChars - sb.Length));
                                    if (n <= 0) break;
                                    sb.Append(buf, 0, n);
                                }
                            }
                            lastFetchBytes = sb.Length;
                            return sb.ToString();
                        }
                    }
                    catch (WebException wex)
                    {
                        var hr = wex.Response as HttpWebResponse;
                        int code = hr == null ? 0 : (int)hr.StatusCode;
                        int retryAfter = 0;
                        if (hr != null)
                        {
                            int.TryParse(hr.Headers["Retry-After"], out retryAfter);
                            hr.Dispose();
                        }
                        // Rate limits and 5xx are transient for every engine, not just GitHub.
                        bool retryable = code == 403 || code == 429 || code >= 500;
                        if (retryable) lastFetchTransient = true;
                        if (retryable && attempts < 2)
                        {
                            int delay = ClampInt(retryAfter > 0 ? retryAfter * 1000 : 1000 * (attempts + 1), 1000, 10000);
                            Thread.Sleep(delay);
                            attempts++;
                            continue;
                        }
                        if (lastFetchStatus == "") lastFetchStatus = code > 0 ? code.ToString() : "ERR";
                        string m = Sanitize(wex.Message);
                        lastFetchError = m.Length > 200 ? m.Substring(0, 200) : m;
                        return "";
                    }
                    catch (Exception ex)
                    {
                        lastFetchTransient = true;
                        if (lastFetchStatus == "") lastFetchStatus = "ERR";
                        string m = Sanitize(ex.Message);
                        lastFetchError = m.Length > 200 ? m.Substring(0, 200) : m;
                        return "";
                    }
                }
            }
            lastFetchStatus = "REDIRECT-LOOP";
            lastFetchTransient = true;
            return "";
        }

        static string DecodeMaybeBase64(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return raw;
            string s = Regex.Replace(raw, "\\s+", "");
            if (s.Length < 40) return raw;
            string normalized = s.Replace('-', '+').Replace('_', '/');
            while (normalized.Length % 4 != 0) normalized += "=";
            if (!Regex.IsMatch(normalized, "^[A-Za-z0-9+/]+={0,2}$")) return raw;
            try
            {
                string t = Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
                // Accept both link lists and base64-encoded Clash YAML subscriptions.
                if (t.IndexOf("://") > 0 ||
                    t.IndexOf("proxies:", StringComparison.OrdinalIgnoreCase) >= 0) return t;
            }
            catch { }
            return raw;
        }

        static List<string> ExtractLinks(string text)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(text)) return res;
            // One pass over the whole document: line-anchored and inline links are both kept.
            string pattern = "(?:vmess|vless|trojan|ss|ssr|hysteria2|hy2|tuic)://[^\\s\\r\\n\"'<>]+";
            foreach (Match m in Regex.Matches(HttpUtility.HtmlDecode(text), pattern, RegexOptions.IgnoreCase))
            {
                string link = m.Value.TrimEnd('>', ',', ')', ';', '.');
                if (link.Length > 0) res.Add(link);
            }
            return res;
        }

        // Normalise any fetched subscription body into a compact link list so a source
        // can be probed once and reused without keeping multi-megabyte page bodies.
        static List<string> LinksFromText(string raw)
        {
            string text = DecodeMaybeBase64(raw);
            var links = ExtractLinks(text);
            foreach (string yl in ExtractFromYaml(text))
                if (!links.Contains(yl, StringComparer.OrdinalIgnoreCase)) links.Add(yl);
            return links;
        }

        // ---------------------- CLASH YAML -> NODE LINKS ----------------------

        static List<string> ExtractFromYaml(string text)
        {
            var res = new List<string>();
            if (string.IsNullOrEmpty(text)) return res;
            if (text.IndexOf("proxies:", StringComparison.OrdinalIgnoreCase) < 0) return res;

            string[] lines = text.Replace("\r", "").Split('\n');
            int start = -1;
            for (int i = 0; i < lines.Length; i++)
                if (lines[i].Trim().Equals("proxies:", StringComparison.OrdinalIgnoreCase)) { start = i + 1; break; }
            if (start < 0) return res;

            var entries = new List<Dictionary<string, string>>();
            Dictionary<string, string> cur = null;
            int entryIndent = -1;
            for (int i = start; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Trim().Length == 0 || line.TrimStart().StartsWith("#")) continue;
                int indent = line.Length - line.TrimStart().Length;
                string t = line.Trim();
                if (indent == 0 && !t.StartsWith("-")) break; // next top-level key
                if (t.StartsWith("- ") || t == "-")
                {
                    if (cur != null) entries.Add(cur);
                    cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    entryIndent = indent;
                    ParseYamlPairs(t.Length > 2 ? t.Substring(2).Trim() : "", cur);
                }
                else if (cur != null && indent > entryIndent)
                {
                    ParseYamlPairs(t, cur);
                }
            }
            if (cur != null) entries.Add(cur);

            foreach (var e in entries)
            {
                string link = YamlToLink(e);
                if (!string.IsNullOrEmpty(link)) res.Add(link);
            }
            return res;
        }

        // Find a mapping colon outside quotes/brackets; a path like /a:b must survive.
        static int FindYamlColon(string s)
        {
            bool quote = false; char qc = '\0'; int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (quote)
                {
                    if (c == qc && (i == 0 || s[i - 1] != '\\')) quote = false;
                    continue;
                }
                if (c == '"' || c == '\'') { quote = true; qc = c; continue; }
                if (c == '{' || c == '[') { depth++; continue; }
                if (c == '}' || c == ']') { depth--; continue; }
                // Compact flow maps may omit the space after ':' (e.g. {path:/ws,host:x.com}).
                // Still reject a scheme separator such as http:// when scanning a value.
                bool schemeSeparator = i + 2 < s.Length && s[i + 1] == '/' && s[i + 2] == '/';
                if (c == ':' && depth == 0 &&
                    (i + 1 == s.Length || char.IsWhiteSpace(s[i + 1]) || !schemeSeparator)) return i;
            }
            return -1;
        }

        static string StripYamlComment(string s)
        {
            bool quote = false; char qc = '\0';
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (quote)
                {
                    if (c == qc && (i == 0 || s[i - 1] != '\\')) quote = false;
                    continue;
                }
                if (c == '"' || c == '\'') { quote = true; qc = c; continue; }
                if (c == '#' && (i == 0 || char.IsWhiteSpace(s[i - 1]))) return s.Substring(0, i);
            }
            return s;
        }

        static string UnquoteYaml(string v)
        {
            v = v.Trim();
            if (v.Length >= 2 && ((v[0] == '"' && v[v.Length - 1] == '"') || (v[0] == '\'' && v[v.Length - 1] == '\'')))
            {
                v = v.Substring(1, v.Length - 2);
                if (v.Length > 0 && (v[0] == '"' || v.Contains("\\")))
                    v = v.Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\");
            }
            return v;
        }

        static void ParseYamlPairs(string s, Dictionary<string, string> d)
        {
            if (string.IsNullOrEmpty(s)) return;
            s = s.Trim();
            if (s.StartsWith("{") && s.EndsWith("}")) s = s.Substring(1, s.Length - 2);
            foreach (string part in SplitYaml(s))
            {
                int i = FindYamlColon(part);
                if (i <= 0) continue;
                string k = UnquoteYaml(part.Substring(0, i));
                string v = UnquoteYaml(StripYamlComment(part.Substring(i + 1)));
                if (k.Length == 0 || v.Length == 0) continue;
                bool nested = v.StartsWith("{") && v.EndsWith("}");
                if (nested)
                {
                    if (k.Equals("headers", StringComparison.OrdinalIgnoreCase))
                    {
                        var hd = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        ParseYamlPairs(v, hd);
                        string hv = YVal(hd, "Host");
                        if (hv.Length == 0) hv = YVal(hd, "host");
                        if (hv.Length > 0 && !d.ContainsKey("host")) d["host"] = hv;
                    }
                    else
                    {
                        ParseYamlPairs(v, d); // flatten ws-opts/http-opts inline maps
                    }
                }
                if (!d.ContainsKey(k)) d[k] = v;
            }
        }

        static List<string> SplitYaml(string s)
        {
            var list = new List<string>();
            var sb = new StringBuilder();
            bool quote = false; char qc = '\0'; int depth = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (quote)
                {
                    sb.Append(c);
                    if (c == qc && (i == 0 || s[i - 1] != '\\')) quote = false;
                    continue;
                }
                if (c == '"' || c == '\'') { quote = true; qc = c; sb.Append(c); continue; }
                if (c == '{' || c == '[') depth++;
                if (c == '}' || c == ']') depth--;
                if (c == ',' && depth == 0) { list.Add(sb.ToString()); sb.Length = 0; continue; }
                sb.Append(c);
            }
            list.Add(sb.ToString());
            return list;
        }

        static string YVal(Dictionary<string, string> d, string k)
        {
            string v; return d.TryGetValue(k, out v) ? v : "";
        }

        static bool YBool(Dictionary<string, string> d, string k)
        {
            string v = YVal(d, k).ToLowerInvariant();
            return v == "true" || v == "1" || v == "yes";
        }

        static string YamlToLink(Dictionary<string, string> d)
        {
            string type = YVal(d, "type").ToLowerInvariant();
            string server = YVal(d, "server");
            string port = YVal(d, "port");
            if (server == "" || port == "") return "";
            string name = YVal(d, "name");
            if (name == "") name = type + "-" + server;

            string net = YVal(d, "network"); if (net == "") net = "tcp";
            string sni = YVal(d, "servername");
            if (sni == "") sni = YVal(d, "sni");
            if (sni == "") sni = YVal(d, "host");
            string host = YVal(d, "host"); if (host == "") host = sni;
            string path = YVal(d, "path"); if (path == "") path = "/";
            string fp = YVal(d, "client-fingerprint"); if (fp == "") fp = "chrome";
            string pbk = YVal(d, "public-key");
            string sid = YVal(d, "short-id");
            string flow = YVal(d, "flow");
            bool reality = pbk != "";
            bool tls = YBool(d, "tls") || sni != "" || type == "trojan" || type == "hysteria2" || type == "hy2";
            string sec = reality ? "reality" : (tls ? "tls" : "none");
            Func<string, string> enc = Uri.EscapeDataString;

            switch (type)
            {
                case "ss":
                {
                    string method = YVal(d, "cipher"); if (method == "") method = "aes-256-gcm";
                    string pw = YVal(d, "password");
                    string user = Convert.ToBase64String(Encoding.UTF8.GetBytes(method + ":" + pw))
                                         .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                    return "ss://" + user + "@" + server + ":" + port + "#" + enc(name);
                }
                case "vmess":
                {
                    string uuid = YVal(d, "uuid");
                    if (uuid == "") return "";
                    var j = new Dictionary<string, object>();
                    j["v"] = "2"; j["ps"] = name; j["add"] = server; j["port"] = port; j["id"] = uuid;
                    j["aid"] = YVal(d, "alterId") == "" ? "0" : YVal(d, "alterId");
                    string pkt = YVal(d, "packet-encoding"); if (pkt == "") pkt = "none";
                    j["net"] = net; j["type"] = pkt; j["host"] = host; j["path"] = path;
                    j["tls"] = tls ? "tls" : ""; j["sni"] = sni;
                    string json = new JavaScriptSerializer().Serialize(j);
                    return "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
                }
                case "vless":
                {
                    string uuid = YVal(d, "uuid");
                    if (uuid == "") return "";
                    string encryption = YVal(d, "encryption"); if (encryption == "") encryption = "none";
                    var q = new StringBuilder("encryption=" + enc(encryption) + "&security=" + sec);
                    if (sni != "") q.Append("&sni=" + enc(sni));
                    if (fp != "") q.Append("&fp=" + enc(fp));
                    if (net != "tcp") q.Append("&type=" + enc(net));
                    if (host != "") q.Append("&host=" + enc(host));
                    if (path != "") q.Append("&path=" + enc(path));
                    if (flow != "" && net == "tcp") q.Append("&flow=" + enc(flow));
                    if (pbk != "") q.Append("&pbk=" + enc(pbk));
                    if (sid != "") q.Append("&sid=" + enc(sid));
                    return "vless://" + uuid + "@" + server + ":" + port + "?" + q + "#" + enc(name);
                }
                case "trojan":
                {
                    string pw = YVal(d, "password");
                    if (pw == "") return "";
                    string tsecurity = YVal(d, "security").ToLowerInvariant();
                    if (tsecurity != "tls" && tsecurity != "none") tsecurity = tls ? "tls" : "none";
                    var q = new StringBuilder("security=" + tsecurity);
                    if (sni != "") q.Append("&sni=" + enc(sni));
                    if (fp != "") q.Append("&fp=" + enc(fp));
                    if (net != "tcp") q.Append("&type=" + enc(net));
                    if (host != "") q.Append("&host=" + enc(host));
                    if (path != "") q.Append("&path=" + enc(path));
                    return "trojan://" + enc(pw) + "@" + server + ":" + port + "?" + q + "#" + enc(name);
                }
                case "hysteria2":
                case "hy2":
                {
                    string pw = YVal(d, "password"); if (pw == "") pw = YVal(d, "auth");
                    if (pw == "") return "";
                    bool insecure = YBool(d, "skip-cert-verify") || YBool(d, "insecure");
                    var q = new StringBuilder();
                    if (sni != "") q.Append("sni=" + enc(sni));
                    if (q.Length > 0) q.Append('&');
                    q.Append("insecure=" + (insecure ? "1" : "0"));
                    string alpn = YVal(d, "alpn"); if (alpn != "") q.Append("&alpn=" + enc(alpn));
                    string up = YVal(d, "up"); if (up != "") q.Append("&up=" + enc(up));
                    string down = YVal(d, "down"); if (down != "") q.Append("&down=" + enc(down));
                    string obfs = YVal(d, "obfs"); if (obfs != "") q.Append("&obfs=" + enc(obfs));
                    string obfsPw = YVal(d, "obfs-password"); if (obfsPw != "") q.Append("&obfs-password=" + enc(obfsPw));
                    return "hysteria2://" + enc(pw) + "@" + server + ":" + port + "?" + q + "#" + enc(name);
                }
                case "tuic":
                {
                    string uuid = YVal(d, "uuid");
                    string pw = YVal(d, "password"); if (pw == "") pw = YVal(d, "token");
                    if (uuid == "" || pw == "") return "";
                    bool insecure = YBool(d, "skip-cert-verify") || YBool(d, "insecure");
                    var q = new StringBuilder();
                    if (sni != "") q.Append("sni=" + enc(sni));
                    string alpn = YVal(d, "alpn");
                    if (alpn != "") { if (q.Length > 0) q.Append('&'); q.Append("alpn=" + enc(alpn)); }
                    if (q.Length > 0) q.Append('&');
                    q.Append("insecure=" + (insecure ? "1" : "0"));
                    string congestion = YVal(d, "congestion-controller");
                    if (congestion != "") q.Append("&congestion=" + enc(congestion));
                    return "tuic://" + enc(uuid) + ":" + enc(pw) + "@" + server + ":" + port + "?" + q + "#" + enc(name);
                }
            }
            return "";
        }

        static string NormalizeLink(string link)
        {
            int p = (link ?? "").IndexOf("://");
            if (p < 0) return link ?? "";
            string scheme = link.Substring(0, p).ToLowerInvariant();
            if (scheme == "hy2") scheme = "hysteria2";
            return scheme + "://" + link.Substring(p + 3);
        }

        static Node ParseLink(string link, string source)
        {
            int p = link.IndexOf("://");
            if (p < 0) return null;
            var n = new Node { Link = NormalizeLink(link), Source = source };
            n.Scheme = link.Substring(0, p).ToLowerInvariant();
            if (n.Scheme == "hy2") n.Scheme = "hysteria2";
            string rest = link.Substring(p + 3);
            string frag = "";
            int h = rest.IndexOf('#');
            if (h >= 0) { frag = rest.Substring(h + 1); rest = rest.Substring(0, h); }
            try { n.Name = HttpUtility.UrlDecode(frag); } catch { n.Name = frag; }

            if (n.Scheme == "vmess")
            {
                try
                {
                    string json = Base64UrlDecode(rest.Trim());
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
                    try { n.Id = Base64UrlDecode(userinfo); }
                    catch { n.Id = HttpUtility.UrlDecode(userinfo); }
                }
                else n.Id = userinfo;
                string hp = rest.Substring(at + 1);
                int q = hp.IndexOf('?');
                if (q >= 0) hp = hp.Substring(0, q); // SIP002 plugin query must not break port parsing
                ParseHostPort(hp, n);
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
            // SIP002 SS links are host:port/ (and may carry a plugin query).
            // Without trimming the slash, int.TryParse("8388/") yields port 0.
            hp = hp.Trim().TrimEnd('/');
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
        static string Q(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }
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
            if (t == "ws" || t == "httpupgrade" || t == "grpc") s += 3;
            if (n.Port == 443 || n.Port == 8443 || n.Port == 2053 || n.Port == 2096 || n.Port == 2087 || n.Port == 2083) s += 2;
            if (IsDomain(n.Host)) s += 1;
            string sni = (n.Sni ?? "").ToLowerInvariant();
            if (sni.EndsWith(".pages.dev") || sni.EndsWith(".workers.dev") || sni.EndsWith(".vercel.app") ||
                sni.EndsWith(".netlify.app") || sni.EndsWith(".cloudflare.com") || sni.EndsWith(".fastly.net")) s += 2;
            if (n.Scheme == "ss" || n.Scheme == "ssr") s -= 7;
            if (!n.TLS && !n.Reality && (t == "tcp" || t == "raw" || t == "")) s -= 5;
            if (IsIp(n.Host) && !n.TLS) s -= 3;
            // Source identity is intentionally not scored: every discovered source is judged
            // by link properties only, so no site gets a permanent advantage.
            return s;
        }

        static int LatencyBonus(int ms)
        {
            if (ms < 0) return 0;
            if (ms <= 80) return 8;
            if (ms <= 150) return 6;
            if (ms <= 250) return 4;
            if (ms <= 400) return 2;
            if (ms <= 800) return 0;
            if (ms <= 1500) return -2;
            return -4;
        }

        static List<Node> Diversify(List<Node> ranked, int maxPerHost, int maxPerSubnet)
        {
            var result = new List<Node>();
            var perHost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var perSubnet = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Node n in ranked)
            {
                string host = (n.Host ?? "").ToLowerInvariant();
                string subnet = SubnetKey(n.Host);
                int hc, sc;
                perHost.TryGetValue(host, out hc);
                perSubnet.TryGetValue(subnet, out sc);
                if (maxPerHost > 0 && hc >= maxPerHost) continue;
                if (maxPerSubnet > 0 && sc >= maxPerSubnet) continue;
                perHost[host] = hc + 1;
                perSubnet[subnet] = sc + 1;
                result.Add(n);
            }
            return result;
        }

        static string SubnetKey(string host)
        {
            if (string.IsNullOrEmpty(host)) return "";
            if (Regex.IsMatch(host, "^\\d{1,3}(\\.\\d{1,3}){3}$"))
            {
                string[] p = host.Split('.');
                return p[0] + "." + p[1] + "." + p[2] + ".0/24";
            }
            return host.ToLowerInvariant(); // domains: rely on per-host cap
        }

        static void ConnectCallback(IAsyncResult ar)
        {
            var st = (ConnState)ar.AsyncState;
            bool ok = false;
            int latency = -1;
            try
            {
                lock (st.Sync)
                {
                    st.Client.EndConnect(ar);
                    latency = (int)st.Watch.ElapsedMilliseconds;
                    ok = true;
                }
            }
            catch { }
            if (ok)
            {
                st.LatencyMs = latency;
                st.Ok = true;
                st.Done = true;
                return;
            }

            // This address failed: close it and try the next validated address.
            lock (st.Sync)
            {
                if (st.Client != null) { try { st.Client.Close(); } catch { } st.Client = null; }
                st.IpIndex++;
                if (st.Ips != null && st.IpIndex < st.Ips.Length && st.Watch != null)
                {
                    try
                    {
                        var next = new TcpClient(st.Ips[st.IpIndex].AddressFamily);
                        st.Client = next;
                        IAsyncResult nextAr = next.BeginConnect(st.Ips[st.IpIndex], st.Node.Port, ConnectCallback, st);
                        st.Handle = nextAr.AsyncWaitHandle;
                        st.Done = false;
                        return;
                    }
                    catch { }
                }
                st.Ok = false;
                st.Done = true;
            }
        }

        static void TestReachability(List<Node> nodes, int timeout, int batchSize)
        {
            for (int start = 0; start < nodes.Count; start += batchSize)
            {
                var states = new List<ConnState>();
                int end = Math.Min(start + batchSize, nodes.Count);
                for (int i = start; i < end; i++)
                {
                    var st = new ConnState { Node = nodes[i] };
                    try
                    {
                        // Connect to validated IPs directly: no second DNS lookup, and try
                        // every safe address instead of giving up on the first AAAA/CDN edge.
                        IPAddress[] ips = ResolveSafeIps(st.Node.Host);
                        if (ips == null || ips.Length == 0) { st.Client = null; st.Done = true; }
                        else
                        {
                            st.Ips = ips.OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
                            st.IpIndex = 0;
                            st.Watch = System.Diagnostics.Stopwatch.StartNew();
                            st.Client = new TcpClient(st.Ips[0].AddressFamily);
                            IAsyncResult ar = st.Client.BeginConnect(st.Ips[0], st.Node.Port, ConnectCallback, st);
                            st.Handle = ar.AsyncWaitHandle;
                        }
                    }
                    catch { st.Client = null; st.Done = true; }
                    states.Add(st);
                }
                // Wait for each node individually instead of giving the whole batch one deadline.
                var watch = System.Diagnostics.Stopwatch.StartNew();
                while (states.Any(x => !x.Done) && watch.ElapsedMilliseconds < timeout)
                {
                    var pending = states.Where(x => !x.Done && x.Handle != null)
                                        .Select(x => x.Handle).ToArray();
                    if (pending.Length == 0) break;
                    // WaitAny accepts at most 64 handles.
                    for (int k = 0; k < pending.Length; k += 64)
                    {
                        int remaining = Math.Max(1, timeout - (int)watch.ElapsedMilliseconds);
                        WaitHandle.WaitAny(pending.Skip(k).Take(64).ToArray(), remaining);
                        if (watch.ElapsedMilliseconds >= timeout) break;
                    }
                }
                foreach (var st in states)
                {
                    if (st.Client == null) continue;
                    if (st.Done && st.Ok)
                    {
                        st.Node.Reachable = true;
                        st.Node.LatencyMs = st.LatencyMs;
                    }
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
            catch { return Console.ReadLine() ?? ""; }
        }

        static string EnsureToken(Dictionary<string, object> cfg)
        {
            // Prefer an environment variable so no secret has to live on disk at all.
            foreach (string name in new string[] { "GITHUB_TOKEN", "V2RAY_GITHUB_TOKEN" })
            {
                string env = (Environment.GetEnvironmentVariable(name) ?? "").Trim();
                if (env.Length > 0) return env;
            }
            string token = GetStr(cfg, "githubToken", "").Trim();
            if (token.Length > 0) return token;
            if (!Environment.UserInteractive) return ""; // never block a scheduled run
            Console.Write("GitHub token (hidden input; local config.json only, Enter to skip): ");
            token = ReadMasked().Trim();
            if (token.Length > 0)
            {
                cfg["githubToken"] = token;
                // Make sure trace/exception redaction also covers an interactively entered token.
                CurrentApiToken = token;
                // Never rewrite the whole config here; a caller-supplied token stays in memory only.
                Console.WriteLine("Token accepted for this run. To persist it, edit config.json manually (and never commit it).");
            }
            return token;
        }

        // ---------------------- CLASH YAML OUTPUT ----------------------

        static string Y(string s)
        {
            if (s == null) s = "";
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
                else if (c < 0x20 || c == 0x7f) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        static string FlowMap(List<string> parts)
        {
            return "{" + string.Join(", ", parts.ToArray()) + "}";
        }

        static Dictionary<string, string> LinkQuery(Node n)
        {
            string link = n.Link ?? "";
            int q = link.IndexOf('?');
            if (q < 0) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string rest = link.Substring(q + 1);
            int h = rest.IndexOf('#');
            if (h >= 0) rest = rest.Substring(0, h);
            return ParseQuery(rest);
        }

        static Dictionary<string, object> VmessJson(Node n)
        {
            try
            {
                string b = n.Link.Substring(n.Link.IndexOf("://") + 3);
                int h = b.IndexOf('#');
                if (h >= 0) b = b.Substring(0, h);
                string json = Base64UrlDecode(b.Trim()); // vmess links may use base64url (-/_)
                return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
            }
            catch { return new Dictionary<string, object>(); }
        }

        static bool Truthy(string v)
        {
            v = (v ?? "").Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes";
        }

        static string ClashName(Node n, HashSet<string> used)
        {
            string baseName = (n.Name ?? "").Trim();
            if (baseName == "") baseName = n.Scheme + "-" + n.Host + "-" + n.Port;
            baseName = baseName.Replace("\r", " ").Replace("\n", " ").Trim();
            if (baseName.Length > 60) baseName = baseName.Substring(0, 60);
            string name = baseName;
            int k = 2;
            while (used.Contains(name)) { name = baseName + " #" + k; k++; }
            used.Add(name);
            return name;
        }

        static string ClashProxy(Node n, string name)
        {
            string scheme = (n.Scheme ?? "").ToLowerInvariant();
            if (scheme == "hy2") scheme = "hysteria2";
            switch (scheme)
            {
                case "vless": return VlessProxy(n, name);
                case "vmess": return VmessProxy(n, name);
                case "trojan": return TrojanProxy(n, name);
                case "ss": return SsProxy(n, name);
                case "hysteria2": return Hysteria2Proxy(n, name);
                case "tuic": return TuicProxy(n, name);
            }
            return "";
        }

        static string VlessProxy(Node n, string name)
        {
            var q = LinkQuery(n);
            string net = Q(q, "type").ToLowerInvariant();
            // type=none / type=raw are common shorthands for plain TCP in VLESS links.
            if (net == "" || net == "raw" || net == "none") net = "tcp";
            if (net != "tcp" && net != "ws" && net != "grpc" && net != "httpupgrade") return "";

            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: vless");
            p.Add("server: " + Y(n.Host));
            p.Add("port: " + n.Port);
            p.Add("uuid: " + Y(n.Id));
            p.Add("udp: true");

            string sec = Q(q, "security").ToLowerInvariant();
            bool reality = sec == "reality" || n.Reality;
            bool tls = reality || sec == "tls" || sec == "xtls" || n.TLS;
            if (tls) p.Add("tls: true");
            string sni = Q(q, "sni"); if (sni == "") sni = Q(q, "peer"); if (sni == "") sni = n.Sni;
            if (tls && sni != "") p.Add("servername: " + Y(sni));
            string fp = Q(q, "fp"); if (fp == "") fp = Q(q, "fingerprint");
            if (reality)
            {
                string pbk = Q(q, "pbk"); if (pbk == "") pbk = Q(q, "publicKey");
                string sid = Q(q, "sid"); if (sid == "") sid = Q(q, "shortId");
                var ro = new List<string>();
                if (pbk != "") ro.Add("public-key: " + Y(pbk));
                if (sid != "") ro.Add("short-id: " + Y(sid));
                if (ro.Count > 0) p.Add("reality-opts: " + FlowMap(ro));
                if (fp == "") fp = "chrome";
            }
            if (fp != "") p.Add("client-fingerprint: " + Y(fp));
            string flow = Q(q, "flow");
            if (flow != "" && net == "tcp") p.Add("flow: " + Y(flow));
            string alpn = Q(q, "alpn");
            if (alpn != "") p.Add("alpn: [" + string.Join(", ", alpn.Split(',').Select(x => Y(x.Trim())).ToArray()) + "]");

            if (net == "ws" || net == "httpupgrade")
            {
                p.Add("network: ws");
                var ws = new List<string>();
                string path = Q(q, "path"); if (path == "") path = "/";
                ws.Add("path: " + Y(path));
                string host = Q(q, "host");
                if (host != "") ws.Add("headers: {Host: " + Y(host) + "}");
                if (net == "httpupgrade") ws.Add("v2ray-http-upgrade: true");
                p.Add("ws-opts: " + FlowMap(ws));
            }
            else if (net == "grpc")
            {
                p.Add("network: grpc");
                string svc = Q(q, "serviceName"); if (svc == "") svc = Q(q, "path").TrimStart('/');
                if (svc != "") p.Add("grpc-opts: {grpc-service-name: " + Y(svc) + "}");
            }
            else
            {
                p.Add("network: tcp");
            }

            if (Truthy(Q(q, "allowInsecure")) || Truthy(Q(q, "insecure")))
                p.Add("skip-cert-verify: true");
            return FlowMap(p);
        }

        static string VmessProxy(Node n, string name)
        {
            var d = VmessJson(n);
            if (d.Count == 0) return "";
            string net = ObjStr(d, "net").ToLowerInvariant();
            if (net == "" || net == "raw" || net == "none") net = "tcp";
            if (net != "tcp" && net != "ws" && net != "grpc") return "";

            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: vmess");
            p.Add("server: " + Y(ObjStr(d, "add")));
            p.Add("port: " + ObjInt(d, "port"));
            p.Add("uuid: " + Y(ObjStr(d, "id")));
            p.Add("alterId: " + ObjInt(d, "aid"));
            string scy = ObjStr(d, "scy"); if (scy == "") scy = "auto";
            p.Add("cipher: " + Y(scy));
            p.Add("udp: true");

            bool tls = ObjStr(d, "tls").Equals("tls", StringComparison.OrdinalIgnoreCase);
            if (tls) p.Add("tls: true");
            string sni = ObjStr(d, "sni"); if (sni == "") sni = ObjStr(d, "host");
            if (tls && sni != "") p.Add("servername: " + Y(sni));
            string fp = ObjStr(d, "fp");
            if (fp != "") p.Add("client-fingerprint: " + Y(fp));
            string alpn = ObjStr(d, "alpn");
            if (alpn != "") p.Add("alpn: [" + string.Join(", ", alpn.Split(',').Select(x => Y(x.Trim())).ToArray()) + "]");

            if (net == "ws")
            {
                p.Add("network: ws");
                var ws = new List<string>();
                string path = ObjStr(d, "path"); if (path == "") path = "/";
                ws.Add("path: " + Y(path));
                string host = ObjStr(d, "host");
                if (host != "") ws.Add("headers: {Host: " + Y(host) + "}");
                p.Add("ws-opts: " + FlowMap(ws));
            }
            else if (net == "grpc")
            {
                p.Add("network: grpc");
                string svc = ObjStr(d, "path").TrimStart('/');
                if (svc != "") p.Add("grpc-opts: {grpc-service-name: " + Y(svc) + "}");
            }
            else
            {
                p.Add("network: tcp");
            }
            return FlowMap(p);
        }

        static string TrojanProxy(Node n, string name)
        {
            var q = LinkQuery(n);
            string net = Q(q, "type").ToLowerInvariant();
            if (net == "" || net == "raw" || net == "none") net = "tcp";
            if (net != "tcp" && net != "ws" && net != "grpc") return "";

            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: trojan");
            p.Add("server: " + Y(n.Host));
            p.Add("port: " + n.Port);
            p.Add("password: " + Y(n.Id));
            p.Add("udp: true");
            string sni = Q(q, "sni"); if (sni == "") sni = Q(q, "peer"); if (sni == "") sni = n.Sni;
            if (sni != "") p.Add("sni: " + Y(sni));
            if (Truthy(Q(q, "allowInsecure")) || Truthy(Q(q, "insecure")))
                p.Add("skip-cert-verify: true");

            if (net == "ws")
            {
                p.Add("network: ws");
                var ws = new List<string>();
                string path = Q(q, "path"); if (path == "") path = "/";
                ws.Add("path: " + Y(path));
                string host = Q(q, "host");
                if (host != "") ws.Add("headers: {Host: " + Y(host) + "}");
                p.Add("ws-opts: " + FlowMap(ws));
            }
            else if (net == "grpc")
            {
                p.Add("network: grpc");
                string svc = Q(q, "serviceName"); if (svc == "") svc = Q(q, "path").TrimStart('/');
                if (svc != "") p.Add("grpc-opts: {grpc-service-name: " + Y(svc) + "}");
            }
            else
            {
                p.Add("network: tcp");
            }
            return FlowMap(p);
        }

        static string SsProxy(Node n, string name)
        {
            var q = LinkQuery(n);
            if (Q(q, "plugin") != "") return "";
            string id = n.Id ?? "";
            int c = id.IndexOf(':');
            if (c <= 0 || c + 1 >= id.Length) return "";
            string method = id.Substring(0, c).Trim();
            string pw = id.Substring(c + 1);
            if (method == "" || pw == "") return "";

            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: ss");
            p.Add("server: " + Y(n.Host));
            p.Add("port: " + n.Port);
            p.Add("cipher: " + Y(method));
            p.Add("password: " + Y(pw));
            p.Add("udp: true");
            return FlowMap(p);
        }

        static string Hysteria2Proxy(Node n, string name)
        {
            if (string.IsNullOrEmpty(n.Id)) return "";
            var q = LinkQuery(n);
            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: hysteria2");
            p.Add("server: " + Y(n.Host));
            p.Add("port: " + n.Port);
            p.Add("password: " + Y(n.Id));
            string sni = Q(q, "sni"); if (sni == "") sni = Q(q, "peer");
            if (sni != "") p.Add("sni: " + Y(sni));
            string obfs = Q(q, "obfs");
            if (obfs != "")
            {
                p.Add("obfs: " + Y(obfs));
                string op = Q(q, "obfs-password");
                if (op != "") p.Add("obfs-password: " + Y(op));
            }
            if (Truthy(Q(q, "allowInsecure")) || Truthy(Q(q, "insecure")) || Truthy(Q(q, "skip-cert-verify")))
                p.Add("skip-cert-verify: true");
            return FlowMap(p);
        }

        static string TuicProxy(Node n, string name)
        {
            string id = n.Id ?? "";
            int c = id.IndexOf(':');
            if (c <= 0 || c + 1 >= id.Length) return "";
            var q = LinkQuery(n);
            var p = new List<string>();
            p.Add("name: " + Y(name));
            p.Add("type: tuic");
            p.Add("server: " + Y(n.Host));
            p.Add("port: " + n.Port);
            p.Add("uuid: " + Y(id.Substring(0, c)));
            p.Add("password: " + Y(id.Substring(c + 1)));
            string sni = Q(q, "sni");
            if (sni != "") p.Add("sni: " + Y(sni));
            string alpn = Q(q, "alpn");
            if (alpn != "") p.Add("alpn: [" + string.Join(", ", alpn.Split(',').Select(x => Y(x.Trim())).ToArray()) + "]");
            if (Truthy(Q(q, "allowInsecure")) || Truthy(Q(q, "insecure")) || Truthy(Q(q, "skip-cert-verify")))
                p.Add("skip-cert-verify: true");
            return FlowMap(p);
        }

        static string BuildClashYaml(List<Node> nodes, out int skipped)
        {
            skipped = 0;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var proxyLines = new List<string>();
            var names = new List<string>();
            foreach (Node n in nodes)
            {
                string name = ClashName(n, used);
                string proxy = ClashProxy(n, name);
                if (proxy == "")
                {
                    used.Remove(name);
                    skipped++;
                    continue;
                }
                proxyLines.Add("  - " + proxy);
                names.Add(name);
            }

            var sb = new StringBuilder();
            sb.AppendLine("# Generated " + DateTime.UtcNow.ToString("u") + " by V2RaySubUpdater");
            sb.AppendLine("# " + names.Count + " nodes from date-verified sources (today/yesterday).");
            sb.AppendLine("# CN ranking is heuristic - NOT verified from mainland China.");
            sb.AppendLine("# For Clash Meta / Mihomo / Clash Verge / Stash.");
            sb.AppendLine("mixed-port: 7890");
            sb.AppendLine("allow-lan: false");
            sb.AppendLine("mode: rule");
            sb.AppendLine("log-level: info");
            sb.AppendLine("ipv6: false");
            if (proxyLines.Count == 0)
            {
                sb.AppendLine("proxies: []");
            }
            else
            {
                sb.AppendLine("proxies:");
                foreach (string line in proxyLines) sb.AppendLine(line);
            }
            sb.AppendLine("proxy-groups:");
            sb.AppendLine("  - name: \"PROXY\"");
            sb.AppendLine("    type: select");
            sb.AppendLine("    proxies:");
            foreach (string name in names) sb.AppendLine("      - " + Y(name));
            sb.AppendLine("      - \"DIRECT\"");
            if (names.Count > 0)
            {
                sb.AppendLine("  - name: \"AUTO\"");
                sb.AppendLine("    type: url-test");
                sb.AppendLine("    url: \"http://www.gstatic.com/generate_204\"");
                sb.AppendLine("    interval: 300");
                sb.AppendLine("    tolerance: 50");
                sb.AppendLine("    proxies:");
                foreach (string name in names.Take(50)) sb.AppendLine("      - " + Y(name));
            }
            sb.AppendLine("rules:");
            sb.AppendLine("  - GEOIP,CN,DIRECT");
            sb.AppendLine("  - MATCH,PROXY");
            return sb.ToString();
        }

        static bool Publish(string content, string clashContent, Dictionary<string, object> cfg)
        {
            string target = GetStr(cfg, "publishTarget", "repo").Trim().ToLowerInvariant();
            if (target == "none")
            {
                Console.WriteLine("Publish disabled (publishTarget=none).");
                return true;
            }
            if (target != "repo" && target != "gist" && target != "both")
            {
                Console.WriteLine("Publish failed: unknown publishTarget '" + target + "'.");
                return false;
            }
            string token = EnsureToken(cfg);
            if (token.Length == 0)
            {
                Console.WriteLine("Publish skipped (no token)." +
                    (GetBool(cfg, "requirePublish", true) ? " requirePublish=true, marking run as failed." : ""));
                return !GetBool(cfg, "requirePublish", true);
            }
            if (!GetBool(cfg, "publishClash", true)) clashContent = "";
            var urls = new List<string>();
            bool ok = true;
            bool gistOk = true, repoOk = true;
            if (target == "gist" || target == "both")
                urls.AddRange(PublishGist(content, clashContent, cfg, token, out gistOk));
            if (target == "repo" || target == "both")
                urls.AddRange(PublishRepo(content, clashContent, cfg, token, out repoOk));
            ok = gistOk && repoOk;
            if (urls.Count > 0)
            {
                WriteAtomic(Path.Combine(AppDir, "subscription_url.txt"),
                    string.Join("\r\n", urls.ToArray()) + "\r\n");
                Console.WriteLine("Subscription URLs written to subscription_url.txt (" + urls.Count + " lines).");
            }
            return ok;
        }

        static List<string> PublishGist(string content, string clashContent, Dictionary<string, object> cfg, string token, out bool ok)
        {
            var urls = new List<string>();
            ok = false;
            try
            {
                var ser = new JavaScriptSerializer();
                string idFile = Path.Combine(AppDir, "gist_id.txt");
                string gistId = File.Exists(idFile)
                    ? File.ReadAllText(idFile, Encoding.UTF8).Trim()
                    : GetStr(cfg, "gistId", "").Trim();
                if (!Regex.IsMatch(gistId, "^[A-Za-z0-9]+$")) gistId = "";
                var file = new Dictionary<string, object> { { "content", content } };
                var files = new Dictionary<string, object> { { "subscription.txt", file } };
                if (!string.IsNullOrEmpty(clashContent))
                    files["free_clash.yaml"] = new Dictionary<string, object> { { "content", clashContent } };
                var body = new Dictionary<string, object> {
                    { "description", GetStr(cfg, "gistDescription", "Auto-discovered free V2Ray subscription") },
                    { "public", GetBool(cfg, "gistPublic", true) },
                    { "files", files }
                };
                string url = gistId.Length == 0 ? "https://api.github.com/gists" : "https://api.github.com/gists/" + gistId;
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = gistId.Length == 0 ? "POST" : "PATCH";
                req.ContentType = "application/json";
                req.Accept = "application/vnd.github+json";
                req.UserAgent = "V2RaySubUpdater";
                req.Timeout = 20000;
                req.ReadWriteTimeout = 20000;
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
                    // Persist the id outside config.json so config.json (with its token) is never rewritten.
                    cfg["gistId"] = id;
                    if (id.Length > 0)
                    {
                        try { WriteAtomic(idFile, id); } catch { }
                        ok = true;
                    }
                    string stableRaw = "https://gist.githubusercontent.com/" + login + "/" + id + "/raw/subscription.txt";
                    string page = "https://gist.github.com/" + login + "/" + id;
                    urls.Add(stableRaw);
                    urls.Add(page);
                    if (!string.IsNullOrEmpty(clashContent))
                    {
                        string clashRaw = "https://gist.githubusercontent.com/" + login + "/" + id + "/raw/free_clash.yaml";
                        urls.Add(clashRaw);
                        Console.WriteLine("Clash URL: " + clashRaw);
                    }
                    Console.WriteLine("Gist published: " + page);
                    Console.WriteLine("Subscription URL: " + stableRaw);
                }
            }
            catch (Exception ex) { Console.WriteLine("Gist publish failed: " + Sanitize(ex.Message)); }
            return urls;
        }

        static string EncodePath(string path)
        {
            if (!IsSafeRepoPath(path)) return "";
            return string.Join("/", path.Split('/').Select(Uri.EscapeDataString).ToArray());
        }

        static bool IsSafeRepoPart(string s)
        {
            return !string.IsNullOrEmpty(s) && Regex.IsMatch(s, "^[A-Za-z0-9_.-]+$") && s != "." && s != "..";
        }

        static bool IsSafeRepoPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            foreach (string seg in path.Split('/'))
            {
                if (seg.Length == 0 || seg == "." || seg == "..") return false;
                if (seg.IndexOfAny(new char[] { '\r', '\n', '\0', '\\' }) >= 0) return false;
            }
            return true;
        }

        static List<string> PublishRepo(string content, string clashContent, Dictionary<string, object> cfg, string token, out bool ok)
        {
            var urls = new List<string>();
            ok = false;
            string owner = GetStr(cfg, "repoOwner", "cheney-hub").Trim();
            string repo = GetStr(cfg, "repoName", "free-clash").Trim();
            string path = GetStr(cfg, "repoPath", "subscription.txt").Trim().TrimStart('/');
            string clashPath = GetStr(cfg, "repoClashPath", "free_clash.yaml").Trim().TrimStart('/');
            string branch = GetStr(cfg, "repoBranch", "").Trim();
            string message = GetStr(cfg, "repoMessage", "Update subscription {date}")
                .Replace("{date}", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'"));
            if (!IsSafeRepoPart(owner) || !IsSafeRepoPart(repo) || !IsSafeRepoPath(path) ||
                (string.IsNullOrEmpty(clashContent) == false && !IsSafeRepoPath(clashPath)) ||
                (branch.Length > 0 && !IsSafeRepoPath(branch)))
            {
                Console.WriteLine("Repo publish skipped: invalid owner/repo/branch/path in config.json.");
                return urls;
            }
            try
            {
                var ser = new JavaScriptSerializer();
                string repoJson = ApiRequest("https://api.github.com/repos/" + owner + "/" + repo, "GET", token, null, false);
                if (repoJson == "")
                {
                    Console.WriteLine("Repo publish failed: cannot read repository info (check token permissions).");
                    return urls;
                }
                var info = ser.Deserialize<Dictionary<string, object>>(repoJson);
                if (branch == "") branch = ObjStr(info, "default_branch");
                if (branch == "") branch = "main";
                if (!IsSafeRepoPath(branch))
                {
                    Console.WriteLine("Repo publish skipped: invalid default branch from API.");
                    return urls;
                }

                if (!PutRepoFile(owner, repo, branch, path, content, message, token, ser)) return urls;

                bool wantClash = !string.IsNullOrEmpty(clashContent);
                bool clashOk = false;
                if (wantClash && clashPath != "")
                    clashOk = PutRepoFile(owner, repo, branch, clashPath, clashContent, message, token, ser);
                ok = !wantClash || clashOk;

                bool mirrors = GetBool(cfg, "includeThirdPartyMirrors", false);
                string raw = "https://raw.githubusercontent.com/" + owner + "/" + repo + "/" + branch + "/" + path;
                string jsd = "https://cdn.jsdelivr.net/gh/" + owner + "/" + repo + "@" + branch + "/" + path;
                urls.Add(raw);
                urls.Add("https://github.com/" + owner + "/" + repo + "/blob/" + branch + "/" + path);
                urls.Add(jsd);
                if (mirrors) urls.Add("https://ghfast.top/" + raw);
                if (clashOk)
                {
                    string craw = "https://raw.githubusercontent.com/" + owner + "/" + repo + "/" + branch + "/" + clashPath;
                    urls.Add(craw);
                    urls.Add("https://github.com/" + owner + "/" + repo + "/blob/" + branch + "/" + clashPath);
                    urls.Add("https://cdn.jsdelivr.net/gh/" + owner + "/" + repo + "@" + branch + "/" + clashPath);
                    if (mirrors) urls.Add("https://ghfast.top/" + craw);
                }

                Console.WriteLine("Repo published: https://github.com/" + owner + "/" + repo);
                Console.WriteLine("Subscription URL: " + raw);
                Console.WriteLine("China mirror: " + jsd);
                if (clashOk)
                    Console.WriteLine("Clash URL: https://raw.githubusercontent.com/" + owner + "/" + repo + "/" + branch + "/" + clashPath);
            }
            catch (Exception ex) { Console.WriteLine("Repo publish failed: " + Sanitize(ex.Message)); }
            return urls;
        }

        static bool PutRepoFile(string owner, string repo, string branch, string path, string content,
                                string message, string token, JavaScriptSerializer ser)
        {
            string encodedPath = EncodePath(path);
            if (encodedPath == "")
            {
                Console.WriteLine("Repo publish failed: unsafe file path " + path);
                return false;
            }
            string apiPath = "https://api.github.com/repos/" + owner + "/" + repo + "/contents/" + encodedPath;
            string put = "";
            for (int putTry = 0; putTry < 2; putTry++)
            {
                string existing = ApiRequest(apiPath + "?ref=" + Uri.EscapeDataString(branch), "GET", token, null, true);
                string sha = "";
                if (existing != "")
                {
                    try { sha = ObjStr(ser.Deserialize<Dictionary<string, object>>(existing), "sha"); }
                    catch { }
                }

                var body = new Dictionary<string, object>();
                body["message"] = message;
                // GitHub expects Base64 of the file bytes. subscription.txt is already Base64 text;
                // free_clash.yaml is plain UTF-8 YAML. Both are encoded once here for transport.
                body["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));
                body["branch"] = branch;
                if (sha != "") body["sha"] = sha;

                put = ApiRequest(apiPath, "PUT", token, ser.Serialize(body), false);
                if (put != "") break;
                if (putTry == 0 && lastApiStatus == 409) continue; // SHA race: refetch and retry once
                break;
            }
            if (put == "")
            {
                Console.WriteLine("Repo publish failed for " + path + " (HTTP " + lastApiStatus + ")");
                return false;
            }
            Console.WriteLine("Repo file updated: " + path);
            return true;
        }

        static string ApiRequest(string url, string method, string token, string jsonBody, bool quiet404)
        {
            lastApiStatus = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = method;
                    req.UserAgent = "V2RaySubUpdater";
                    req.Accept = "application/vnd.github+json";
                    req.Timeout = 20000;
                    req.ReadWriteTimeout = 20000;
                    req.Headers["Authorization"] = "Bearer " + token;
                    req.Headers["X-GitHub-Api-Version"] = "2022-11-28";
                    if (jsonBody != null)
                    {
                        req.ContentType = "application/json";
                        byte[] data = Encoding.UTF8.GetBytes(jsonBody);
                        req.ContentLength = data.Length;
                        using (var s = req.GetRequestStream()) s.Write(data, 0, data.Length);
                    }
                    using (var resp = (HttpWebResponse)req.GetResponse())
                    {
                        lastApiStatus = (int)resp.StatusCode;
                        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                            return sr.ReadToEnd();
                    }
                }
                catch (WebException wex)
                {
                    int code = 0;
                    string body = "";
                    int retryAfter = 0;
                    bool rateLimited = false;
                    using (var hr = wex.Response as HttpWebResponse)
                    {
                        if (hr != null)
                        {
                            code = (int)hr.StatusCode;
                            int.TryParse(hr.Headers["Retry-After"], out retryAfter);
                            int remaining;
                            // A 403 with no rate-limit signal is a permanent permission
                            // error; retrying it only wastes time.
                            if (int.TryParse(hr.Headers["X-RateLimit-Remaining"], out remaining) && remaining == 0)
                                rateLimited = true;
                            try
                            {
                                using (var sr = new StreamReader(hr.GetResponseStream(), Encoding.UTF8))
                                    body = sr.ReadToEnd();
                            }
                            catch { }
                        }
                    }
                    lastApiStatus = code;
                    if (quiet404 && code == 404) return "";
                    if ((code == 429 || code >= 500 || (code == 403 && rateLimited)) && attempt < 2)
                    {
                        int delay = ClampInt(retryAfter > 0 ? retryAfter * 1000 : 1000 * (attempt + 1), 1000, 10000);
                        Thread.Sleep(delay);
                        continue;
                    }
                    string msg = Sanitize(wex.Message);
                    try
                    {
                        var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body);
                        if (d != null)
                        {
                            string m = ObjStr(d, "message");
                            if (m != "") msg = Sanitize(m);
                        }
                    }
                    catch { }
                    Console.WriteLine("  GitHub API " + method + " -> HTTP " + code + " " + msg);
                    return "";
                }
                catch (Exception ex)
                {
                    lastApiStatus = 0;
                    if (attempt < 2) { Thread.Sleep(1000 * (attempt + 1)); continue; }
                    Console.WriteLine("  GitHub API error: " + Sanitize(ex.Message));
                    return "";
                }
            }
            return "";
        }
    }
}
