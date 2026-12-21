using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DaiseyTracker;

/// <summary>
/// daisey-work-PCNAME.json: what was worked on inside a project, for the Progress page's reports.
/// Its own file; the daily summaries and what Daisey gets don't change.
/// - jobs: active minutes per company, from window titles that name a company in Job Hunt\jobs.json.
/// - jobPages: other job pages (careers / application words in the title), so an application elsewhere isn't missed.
/// - fmod: FMOD events and snapshots saved that day while FMOD Studio was in use on this PC.
/// Everything else (mail subjects, bank pages...) is never written. All reads are read-only.
/// </summary>
static class WorkLog
{
    const int Days = 45, Version = 2;
    const long JoinMs = 5 * 60_000;      // same company again within 5 min = one sitting
    const long FmodNearMs = 20 * 60_000; // FMOD in front within 20 min of the save, else a teammate's sync wrote the file
    const int MassSave = 40;             // this many files saved in one minute = conversion or sync, not work

    static readonly string Cache = Path.Combine(Paths.Data, "work-log.json");
    static readonly string FmodList = Path.Combine(Paths.Data, "fmod-folders.txt"); // optional: one FMOD project folder per line
    static readonly object Gate = new();

    static readonly Regex JobWords = new(
        @"\b(careers?|apply|applying|application|jobs?|hiring|recruit(ing|ment|er)?|vacanc(y|ies)|cover letter|cv|resume)\b|משרה|משרות|דרושים|קורות חיים|מועמדות",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Mail = new(@"[\w.+-]+@[\w-]+(\.[\w-]+)+");
    static readonly Regex Suffix = new(@"\s+[-—–]\s+(Google Chrome|Microsoft\W{0,2}Edge|Mozilla Firefox|Brave|Opera|Vivaldi|Arc)$", RegexOptions.IgnoreCase);
    static readonly Regex Counter = new(@"^\(\d+\+?\)\s*");
    // Mail, chat and bank titles hold other people's words: only a company name counts there, never job words alone.
    static readonly Regex Private = new(@"gmail|outlook|whatsapp|telegram|messenger|discord|\bbank\b|בנק|חשבון", RegexOptions.IgnoreCase);
    // Building the job tools or the tracker itself isn't applying.
    static readonly Regex Tools = new(@"job hub|progress|daisey|github|\bcron\b", RegexOptions.IgnoreCase);

    public sealed record Company(string Name, Regex Re, bool Weak);
    public sealed record Save(string Project, string Name, long At);

    /// <summary>Updates the log and writes it to Drive. Past days are computed once, today and yesterday every time.</summary>
    public static void Update(Store store)
    {
        if (Paths.SyncDir() is not { } sync) return;
        if (!Monitor.TryEnter(Gate)) return;
        try
        {
            var companies = JobList(Path.GetDirectoryName(sync)!) is { } list ? Companies(list) : null;
            var node = Build(store, Summary.Today, Load(), companies, Saves(FmodFolders(), DateTime.Now.AddDays(-Days)));
            var json = node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Summary.AtomicWrite(Cache, json);
            Directory.CreateDirectory(sync);
            Summary.AtomicWrite(Path.Combine(sync, $"daisey-work-{Summary.Device}.json"), json);
        }
        finally { Monitor.Exit(Gate); }
    }

    static JsonObject? Load()
    {
        try
        {
            var o = File.Exists(Cache) ? JsonNode.Parse(File.ReadAllText(Cache)) as JsonObject : null;
            return o?["v"]?.GetValue<int>() == Version ? o["days"] as JsonObject : null;
        }
        catch { return null; }
    }

    public static JsonObject Build(Store store, DateTime today, JsonObject? old, List<Company>? companies, List<Save> saves)
    {
        var days = new JsonObject();
        for (var d = today.AddDays(-Days); d <= today; d = d.AddDays(1))
        {
            var key = d.ToString("yyyy-MM-dd");
            var was = old?[key] as JsonObject;
            // jobs.json unreadable right now: keep what past runs found, only refresh FMOD.
            bool redo = was?["seen"] is null || d >= today.AddDays(-1); // seen = scanned with the company list in hand
            long start = Ms(d.AddHours(Summary.DayStartHour)), end = Ms(d.AddDays(1).AddHours(Summary.DayStartHour));
            var day = redo && companies is not null ? Jobs(store, start, end, companies) : was?.DeepClone().AsObject() ?? new JsonObject();
            // A file only keeps its last save time, so names found on earlier runs stay.
            Fmod(store, day, was, saves.Where(s => s.At >= start && s.At < end).ToList(), start, end);
            if (redo && companies is not null) day["seen"] = true;
            if (day.Count > 0) days[key] = day;
        }
        return new JsonObject
        {
            ["v"] = Version, ["device"] = Summary.Device,
            ["updatedAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["days"] = days,
        };
    }

    // ---- job applications ----
    static JsonObject Jobs(Store store, long start, long end, List<Company> companies)
    {
        var afk = store.Query("afk", start, end).Where(e => e.Data == Summary.AfkData).Select(e => (S: e.Ts, E: e.End)).ToList();
        var hits = new Dictionary<string, List<(long S, long E, string Title)>>();
        var pages = new Dictionary<string, double>();
        foreach (var ev in store.Query("window", start, end))
        {
            string app, title;
            using (var j = JsonDocument.Parse(ev.Data))
            {
                app = j.RootElement.GetProperty("app").GetString() ?? "";
                title = j.RootElement.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
            }
            title = Clean(title);
            if (title.Length == 0 || Tools.IsMatch(title)) continue;
            long s = Math.Max(ev.Ts, start), e = Math.Min(ev.End, end);
            if (e <= s) continue;
            bool words = JobWords.IsMatch(title);
            var c = companies.FirstOrDefault(c => (!c.Weak || words) && c.Re.IsMatch(title));
            if (c is not null)
            {
                if (!hits.TryGetValue(c.Name, out var l)) hits[c.Name] = l = new();
                l.Add((s, e, title));
            }
            else if (words && Sites.IsBrowser(app) && !Private.IsMatch(title))
                pages[title] = pages.GetValueOrDefault(title) + Active((s, e), afk);
        }

        var o = new JsonObject();
        var jobs = new JsonArray();
        foreach (var (name, l) in hits.OrderBy(h => h.Value[0].S))
        {
            // One sitting = the company's windows plus short hops between them (the mail, the form, the letter).
            var sit = new List<(long S, long E)>();
            foreach (var h in l)
                if (sit.Count > 0 && h.S - sit[^1].E <= JoinMs) sit[^1] = (sit[^1].S, Math.Max(sit[^1].E, h.E));
                else sit.Add((h.S, h.E));
            var min = sit.Sum(x => Active(x, afk));
            if (min < 0.5) continue;
            jobs.Add(new JsonObject
            {
                ["company"] = name, ["min"] = Math.Round(min, 1), ["from"] = Hm(sit[0].S), ["to"] = Hm(sit[^1].E),
                ["titles"] = new JsonArray(l.GroupBy(x => x.Title).OrderByDescending(g => g.Sum(x => x.E - x.S)).Take(4)
                    .Select(g => (JsonNode)JsonValue.Create(g.Key)!).ToArray()),
            });
        }
        if (jobs.Count > 0) o["jobs"] = jobs;
        var pg = pages.Where(p => p.Value >= 1).OrderByDescending(p => p.Value).Take(8).ToList();
        if (pg.Count > 0)
            o["jobPages"] = new JsonArray(pg.Select(p => (JsonNode)new JsonObject { ["title"] = p.Key, ["min"] = Math.Round(p.Value, 1) }).ToArray());
        return o;
    }

    static string? _jobList;

    /// <summary>"Job Hunt\jobs.json" in My Drive or up to two folders down (Mor keeps it inside another folder).</summary>
    public static string? JobList(string drive)
    {
        if (_jobList is not null && File.Exists(_jobList)) return _jobList;
        var level = new List<string> { drive };
        for (int i = 0; i < 3; i++)
        {
            foreach (var d in level)
                if (Path.Combine(d, "Job Hunt", "jobs.json") is var f && File.Exists(f)) return _jobList = f;
            level = level.SelectMany(d => { try { return Directory.GetDirectories(d); } catch { return Array.Empty<string>(); } }).ToList();
        }
        return null;
    }

    /// <summary>Companies in jobs.json that are open, or closed in the last 60 days. Null = file missing or unreadable.</summary>
    public static List<Company>? Companies(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var list = new List<Company>();
            foreach (var x in JsonNode.Parse(File.ReadAllText(path))!.AsArray())
            {
                var name = Regex.Replace(x?["company"]?.GetValue<string>() ?? "", @"\s*\(.*?\)", "").Trim();
                if (name.Length < 3 || list.Any(c => c.Name == name)) continue;
                if (x!["stage"]?.GetValue<string>() is "passed" or "denied" &&
                    DateTime.TryParse(x["stage_at"]?.GetValue<string>(), out var at) && at < DateTime.Now.AddDays(-60)) continue;
                // A short one-word name ("Side") is also a plain word: exact case, and only next to job words.
                bool weak = name.Length <= 5 && !name.Contains(' ');
                list.Add(new(name, new Regex(@"(?<!\w)" + Regex.Escape(name) + @"(?!\w)", weak ? RegexOptions.None : RegexOptions.IgnoreCase), weak));
            }
            return list;
        }
        catch { return null; }
    }

    static string Clean(string t)
    {
        t = Counter.Replace(Suffix.Replace(t.Trim(), ""), "");
        t = Mail.Replace(t, "").Trim();
        return t.Length > 90 ? t[..90] : t;
    }

    // ---- FMOD ----
    static void Fmod(Store store, JsonObject day, JsonObject? was, List<Save> saves, long start, long end)
    {
        var found = new Dictionary<string, JsonObject>();
        foreach (var x in (was?["fmod"] as JsonArray)?.OfType<JsonObject>() ?? [])
            found[$"{x["project"]}|{x["name"]}"] = x.DeepClone().AsObject();
        if (saves.Count > 0)
        {
            var use = store.Query("window", start - FmodNearMs, end + FmodNearMs)
                .Where(e => e.Data.Contains("FMOD Studio", StringComparison.OrdinalIgnoreCase)).ToList();
            var mass = saves.GroupBy(s => s.At / 60_000).Where(g => g.Count() >= MassSave).Select(g => g.Key).ToHashSet();
            foreach (var s in saves.OrderBy(s => s.At))
                if (!mass.Contains(s.At / 60_000) && use.Any(u => u.Ts - FmodNearMs <= s.At && u.End + FmodNearMs >= s.At))
                    found[$"{s.Project}|{s.Name}"] = new JsonObject { ["project"] = s.Project, ["name"] = s.Name, ["at"] = Hm(s.At) };
        }
        day.Remove("fmod");
        if (found.Count > 0) day["fmod"] = new JsonArray(found.Values.Select(v => (JsonNode)v).ToArray());
    }

    /// <summary>Events and snapshots in the projects' Metadata, saved since <paramref name="since"/>.</summary>
    public static List<Save> Saves(IEnumerable<string> projects, DateTime since)
    {
        var list = new List<Save>();
        foreach (var dir in projects)
            foreach (var kind in new[] { "Event", "Snapshot" })
                try
                {
                    var folder = new DirectoryInfo(Path.Combine(dir, "Metadata", kind));
                    if (!folder.Exists) continue;
                    foreach (var f in folder.EnumerateFiles("*.xml"))
                        if (f.LastWriteTime >= since && EventName(f.FullName) is { } name)
                            list.Add(new(Path.GetFileName(dir), name, new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
        return list;
    }

    static readonly Regex NameTag = new(@"<property name=""name"">\s*<value>(.*?)</value>", RegexOptions.Singleline);

    static string? EventName(string file)
    {
        // The event's own name sits at the top of the file. Shared read: never blocks FMOD's save.
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new char[4096];
        int n = new StreamReader(fs).ReadBlock(buf, 0, buf.Length);
        var m = NameTag.Match(new string(buf, 0, n));
        return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : null;
    }

    static List<string>? _fmod;
    static DateTime _fmodAt;

    /// <summary>FMOD project folders (hold a .fspro) up to 4 levels under the desktop, looked up once a day.</summary>
    static List<string> FmodFolders()
    {
        if (File.Exists(FmodList)) return File.ReadAllLines(FmodList).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (_fmod is not null && DateTime.Now - _fmodAt < TimeSpan.FromDays(1)) return _fmod;
        var found = new List<string>();
        foreach (var root in new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop") }.Distinct(StringComparer.OrdinalIgnoreCase))
            if (Directory.Exists(root)) Find(root, 0, found);
        _fmodAt = DateTime.Now;
        return _fmod = found;
    }

    static readonly string[] Skip = { "Backup", "Cubase", "Intermediate", "DerivedDataCache", "Saved", "Binaries", "Content", "node_modules" };

    public static void Find(string dir, int depth, List<string> found)
    {
        try
        {
            if (Directory.EnumerateFiles(dir, "*.fspro").Any()) { found.Add(dir); return; }
            if (depth >= 4) return;
            foreach (var d in Directory.EnumerateDirectories(dir))
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith('.') || Skip.Any(s => n.StartsWith(s, StringComparison.OrdinalIgnoreCase))) continue;
                Find(d, depth + 1, found);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // ---- helpers ----
    static long Ms(DateTime local) => new DateTimeOffset(local).ToUnixTimeMilliseconds();
    static string Hm(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).LocalDateTime.ToString("HH:mm");

    static double Active((long S, long E) x, List<(long S, long E)> afk) =>
        Summary.Subtract(x, afk).Sum(p => Math.Max(0, p.E - p.S)) / 60000.0;
}
