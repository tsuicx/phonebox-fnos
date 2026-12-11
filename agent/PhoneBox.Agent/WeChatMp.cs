using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// The WeChat Official Account widget's numbers, read from the signed-in MP backend (mp.weixin.qq.com).
/// A personal account cannot call any of the platform's data APIs — user management, data analysis and the comment API
/// are for certified enterprise accounts only — so the agent asks the same backend pages an editor sees, with the
/// cookie and token of the user's own session. The session stays on this computer; the phone only gets the numbers.
/// </summary>
/// <remarks>
/// Nothing here is a public API: the backend's field names and paths change without notice, and a session ends when the
/// backend decides it has. Every read is defensive — an unreadable page leaves the last good numbers in place and
/// reports why (<c>expired</c>, <c>partial</c>, <c>error</c>) — so a renamed field shows as a stale panel, never as a
/// crash. <c>GET /api/wechatmp?debug=1</c> returns, per request, its status, kind and the backend's own <c>ret</c>, the
/// first 1,500 characters of the answer, the markup around the follower label, the count fields of the home page's
/// script, the 内容分析 list rows and the first detail page's own numbers — which is what a broken parse needs to be
/// fixed. The per-article numbers come from the console's 统计 → 内容分析 pages, which a personal account answers even
/// though every data API of the platform is closed to it: the analysis list names each article with its msgid, and the
/// detail page of one msgid carries that article's counts, printed in the page's own markup.
/// </remarks>
public static partial class WeChatMp
{
    private const string Origin = "https://mp.weixin.qq.com";
    /// <summary>Articles fetched and answered to the phone: enough that the hottest read of the past week is
    /// among them, even for an account that publishes daily.</summary>
    private const int FetchArticles = 30;
    /// <summary>Detail pages asked at most (each is a full page of markup; a running one is always among them).</summary>
    private const int MaxDetails = 12;
    private const long RetryMs = 45 * 1000;
    private const int RawKeep = 6;
    private const int RawChars = 1500;
    private const int ProbeKeep = 16;
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    /// <summary>The fields the console's session is made of. Only <c>slave_sid</c> is fatal when missing; the others
    /// are reported because a paste that lost them has usually lost the session as well.</summary>
    private static readonly string[] SessionCookies = ["bizuin", "slave_sid", "slave_user", "data_ticket"];

    /// <summary>What a <c>Set-Cookie</c> reply carries besides the name and value; a request's Cookie header never has
    /// these, so their presence says the paste came from the wrong pane of the developer tools.</summary>
    private static readonly HashSet<string> SetCookieAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "path", "domain", "expires", "max-age", "secure", "httponly", "samesite", "priority",
        "partitioned", "size", "hostonly", "host-only", "session", "comment", "version",
    };

    /// <summary>Which field of an article row carries which number. The console has renamed these more than once and
    /// numbers them differently for 群发 and 发布 rows, so a row is read by matching names, not by position.</summary>
    private static readonly string[] ReadKeys = ["read", "click", "pv"];
    private static readonly string[] LikeKeys = ["like", "praise", "zan"];
    private static readonly string[] LikeAvoid = ["old_like", "dislike", "unlike"];
    private static readonly string[] RecommendKeys = ["old_like", "zaikan", "wow", "recommend", "in_like"];
    private static readonly string[] CommentKeys = ["comment"];

    private static readonly object Gate = new();
    private static readonly List<string> Raw = [];
    private static readonly List<object> Probes = [];
    private static readonly HashSet<string> ProbeNames = new(StringComparer.Ordinal);
    private static readonly List<string> ArticleKeys = [];
    private static readonly List<string> GroupKeys = [];
    private static readonly List<string> ListKeys = [];
    private static object? AnalysisReport;
    private static object? DetailReport;
    private static string[] CookieFound = [];
    private static string[] CookieMissing = [];
    private static int CookieAttributes;
    private static bool CookieReply;
    private static object? HomeReport;
    private static Task<Snapshot>? Pending;
    private static long Attempted;
    private static Snapshot? Previous;

    /// <summary>One read. <c>State</c> is <c>ok</c>, <c>partial</c>, <c>expired</c>, <c>unconfigured</c> or <c>error</c>.</summary>
    internal sealed record Snapshot(string State, bool Live, int Followers, int? NewUsers, int? Cancelled, long? Reads,
        long? Shares, long? UnreadComments, long Updated, string? Error, List<object> Trend, List<object> Articles);

    /// <summary>
    /// The unread comments and replies, read from the comment threads the console's 留言管理 page reads
    /// (<c>misc/appmsgcomment?action=list_latest_comment</c>). The threads answer in real time — today's articles
    /// included, unlike the daily analysis pipeline — and carry the author's read position
    /// (<c>last_read_id</c>): a comment with a higher id is one the author has not seen, and each comment counts
    /// its own unread replies (<c>new_reply.new_reply_total_cnt</c>). The bootstrap's red dots stay zero for all of
    /// this, so they are not read. <paramref name="perArticle"/> collects the count per appmsgid.
    /// </summary>
    internal static long UnreadComments(JsonElement? list, Dictionary<string, long>? perArticle = null)
    {
        var total = 0L;
        if (list is not { ValueKind: JsonValueKind.Object } root) return 0;
        if (!root.TryGetProperty("app_msg_list", out var raw) || raw.ValueKind != JsonValueKind.String) return 0;
        JsonElement app;
        try { using var parsed = JsonDocument.Parse(raw.GetString()!); app = parsed.RootElement.Clone(); }
        catch (JsonException) { return 0; }
        foreach (var row in Objects(app))
        {
            if (!row.TryGetProperty("comment", out var thread) || thread.ValueKind != JsonValueKind.Object) continue;
            if (!thread.TryGetProperty("comment", out var comments) || comments.ValueKind != JsonValueKind.Array) continue;
            var lastRead = Num(thread, "last_read_id") ?? 0;
            var unread = 0L;
            foreach (var comment in comments.EnumerateArray())
            {
                if ((Num(comment, "id") ?? 0) > lastRead) unread++;
                if (comment.TryGetProperty("new_reply", out var replies) && replies.ValueKind == JsonValueKind.Object)
                    unread += Num(replies, "new_reply_total_cnt") ?? 0;
            }
            if (unread <= 0) continue;
            total += unread;
            if (perArticle is not null && Num(row, "id") is { } appId)
                perArticle[appId.ToString(CultureInfo.InvariantCulture)] = unread;
        }
        return total;
    }

    /// <summary>What every request needs: the cleaned cookie and the console page to claim as the referrer.</summary>
    private sealed record WebSession(string Cookie, string Referer);

    /// <summary>One answer, kept for the debug report: what was asked, what came back, and what kind of thing it was.</summary>
    private sealed record Page(string? Text, int Status, string Type, int Bytes);

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
    })
    { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    /// <summary>The console's overview strip prints three numbers, each in a <c>…__desc</c> element followed by its
    /// label; the total users one is the number we want.</summary>
    [GeneratedRegex(@"__desc""[^>]*>\s*([\d,]+)\s*<")]
    private static partial Regex OverviewNumber();

    /// <summary>The account header carries the same total as <c>…user_num"><span>1,234</span></c>.</summary>
    [GeneratedRegex(@"user_num[\s\S]{0,200}?>\s*([\d,]{1,15})\s*<")]
    private static partial Regex HeaderNumber();

    /// <summary>Any number, for the label's neighbours: the console has put the total above the label and after it
    /// in different builds, and either side is closer than anything else on the page.</summary>
    [GeneratedRegex(@"\d[\d,]*")]
    private static partial Regex AnyNumber();

    /// <summary>The count as an inline object rather than rendered markup — the field is named one of a handful of
    /// ways depending on the build, so all of them are asked for by name.</summary>
    [GeneratedRegex(
        @"""(?:total_user_count|total_user|total_fans|fans_count|fans_num|user_count|subscriber_count|followers?)""\s*:\s*""?(\d{1,15})")]
    private static partial Regex TotalUserCount();

    /// <summary>The console's msgid ("2247484064_1") — the id the 内容分析 pages key their rows by, which a publish
    /// row's <c>aid</c> already carries in this exact shape.</summary>
    [GeneratedRegex(@"^\d+_\d+$")]
    private static partial Regex MsgidShape();

    /// <summary>The widget's data: the follower count, a seven-day trend and the latest articles with their numbers.
    /// <paramref name="debug"/> adds the raw answers, which only the local port may ask for.</summary>
    public static async Task<object> ReadAsync(WeChatMpConfig cfg, bool debug = false)
    {
        if (!cfg.Configured)
            return new
            {
                state = "unconfigured", live = false, followers = 0, newUsers = (int?)null, cancelled = (int?)null,
                reads = (long?)null, shares = (long?)null, unreadComments = (long?)null, updated = 0L,
                error = "Add the backend cookie and token in Settings", trend = new List<object>(), articles = new List<object>(),
                cookie = debug ? CookieReport() : null,
                home = debug ? HomeReport : null,
                probes = debug ? ProbeCopy() : null,
                articleFields = debug ? ArticleKeysCopy() : null,
                groupFields = debug ? GroupKeysCopy() : null,
                listFields = debug ? ListKeysCopy() : null,
                analysis = debug ? AnalysisReport : null,
                detail = debug ? DetailReport : null,
                raw = debug ? RawCopy() : null,
            };
        Task<Snapshot> request;
        lock (Gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var stale = Previous is { State: "expired" or "error" };
            var every = Math.Clamp(cfg.RefreshMinutes, 1, 180) * 60_000L;
            if (Pending is null || now - Attempted >= (stale ? Math.Min(RetryMs, every) : every))
            {
                // The fetch is shared by every caller, so it outlives the request that started it: a phone that goes
                // away mid-read must not leave a cancelled task behind for the next one.
                Pending = FetchAsync(cfg, Previous);
                Attempted = now;
            }
            request = Pending;
        }
        var snapshot = await request;
        if (snapshot.State is "ok" or "partial") Previous = snapshot;
        return new
        {
            state = snapshot.State, live = snapshot.Live, followers = snapshot.Followers, newUsers = snapshot.NewUsers,
            cancelled = snapshot.Cancelled, reads = snapshot.Reads, shares = snapshot.Shares,
            unreadComments = snapshot.UnreadComments,
            updated = snapshot.Updated, error = snapshot.Error,
            trend = snapshot.Trend, articles = snapshot.Articles,
            cookie = debug ? CookieReport() : null,
            home = debug ? HomeReport : null,
            probes = debug ? ProbeCopy() : null,
            articleFields = debug ? ArticleKeysCopy() : null,
            groupFields = debug ? GroupKeysCopy() : null,
            listFields = debug ? ListKeysCopy() : null,
            detail = debug ? DetailReport : null,
            analysis = debug ? AnalysisReport : null,
            raw = debug ? RawCopy() : null,
        };
    }

    /// <summary>Which cookie fields the paste carried, never their values: the fastest way to see a bad paste.</summary>
    private static object CookieReport()
    {
        lock (Gate)
            return new
            {
                found = CookieFound, missing = CookieMissing, expected = SessionCookies,
                // Non-zero means the paste carried a Set-Cookie reply's attributes (Path/Expires), which were dropped;
                // reply means a "Set-Cookie:" line was in the paste at all.
                attributes = CookieAttributes, reply = CookieReply,
            };
    }

    private static string[] RawCopy()
    {
        lock (Gate) return [.. Raw];
    }

    private static object[] ProbeCopy()
    {
        lock (Gate) return [.. Probes];
    }

    private static string[] ArticleKeysCopy()
    {
        lock (Gate) return [.. ArticleKeys];
    }

    private static string[] GroupKeysCopy()
    {
        lock (Gate) return [.. GroupKeys];
    }

    private static string[] ListKeysCopy()
    {
        lock (Gate) return [.. ListKeys];
    }

    private static async Task<Snapshot> FetchAsync(WeChatMpConfig cfg, Snapshot? previous)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var token = Uri.EscapeDataString(cfg.Token!.Trim());
        var pasted = ParseCookie(cfg.Cookie!);
        var (cookie, names, attributes) = (pasted.Header, pasted.Names, pasted.Attributes);
        var missing = SessionCookies.Where(n => !names.Contains(n, StringComparer.OrdinalIgnoreCase)).ToArray();
        lock (Gate)
        {
            CookieFound = names;
            CookieMissing = missing;
            CookieAttributes = attributes;
            CookieReply = pasted.Reply;
        }

        // A paste that cannot be a session is worth naming: the console answers "invalid session" for a missing
        // slave_sid too, which reads as "your session ended" when the real fault is the paste. A paste that merely
        // lacks a field we expect is still asked for real — the console, not this list, decides what a session is.
        var fatal = names.Length == 0
            ? "Not a Cookie header: paste the value after \"Cookie:\", without the word itself"
            : !names.Contains("slave_sid", StringComparer.OrdinalIgnoreCase) && (attributes > 0 || pasted.Reply)
                ? "That is a Set-Cookie reply, not the request's Cookie line: copy the Cookie row under Request Headers"
                : cfg.Token!.Trim().Any(c => !char.IsDigit(c))
                    ? "The token is the digits after token= in the address bar, nothing else"
                    : null;
        if (fatal is not null)
            return previous is { } stale
                ? stale with { State = "error", Error = fatal }
                : new Snapshot("error", false, 0, null, null, null, null, null, now, fatal, [], []);

        lock (Gate)
        {
            Raw.Clear();
            Probes.Clear();
            ArticleKeys.Clear();
            GroupKeys.Clear();
            ListKeys.Clear();
            AnalysisReport = null;
            DetailReport = null;
            HomeReport = null;
            ProbeNames.Clear();
        }

        var yesterday = DateTime.Now.AddDays(-1);
        var begin = yesterday.AddDays(-6);
        var session = new WebSession(cookie, $"{Origin}/cgi-bin/home?t=home/index&token={token}");

        // 1. The backend pages, asked for at once: the phone waits on this read, so one slow page must not queue the
        //    others behind it. Each has its own eight-second limit (see Http).
        //
        //    The home page is asked twice: as a document, because that is what the editor's browser renders and the
        //    total is printed next to its label, and as the XHR the page's own script uses, because a build that
        //    fills the label from script leaves the markup empty and puts the number in the answer instead.
        var homeTask = HomeAsync(session, $"/cgi-bin/home?t=home/index&token={token}&lang=zh_CN");
        var homeJsonTask = JsonAsync(session,
            $"/cgi-bin/home?t=home/index&token={token}&lang=zh_CN&f=json&ajax=1");
        // Two spellings of the user analysis page: the console moved between /misc/ and /cgi-bin/ over the years
        // and answers the one it does not use with the single-page shell, so both are tried and the first JSON wins.
        var summaryTask = FirstJsonAsync(session,
            $"/misc/useranalysis?action=user_summary&begin_date={Day(begin)}&end_date={Day(yesterday)}&token={token}&lang=zh_CN&f=json&ajax=1",
            $"/cgi-bin/useranalysis?action=user_summary&begin_date={Day(begin)}&end_date={Day(yesterday)}&token={token}&lang=zh_CN&f=json&ajax=1");
        var totalsTask = FirstJsonAsync(session,
            $"/misc/useranalysis?action=user_cumulate&begin_date={Day(begin)}&end_date={Day(yesterday)}&token={token}&lang=zh_CN&f=json&ajax=1",
            $"/cgi-bin/useranalysis?action=user_cumulate&begin_date={Day(begin)}&end_date={Day(yesterday)}&token={token}&lang=zh_CN&f=json&ajax=1");
        // 发布 rows (free publishing) and 群发 rows (mass send) answer different endpoints, and one account may have
        // only one kind; both lists are read and merged, so the articles come from whichever one the account uses.
        // Neither row carries live counts any more — those come from 内容分析 below — but a row's aid is the msgid
        // the analysis pages key their data by, which is why both are still asked for.
        var publishTask = JsonAsync(session,
            $"/cgi-bin/appmsgpublish?sub=list&search_field=null&begin=0&count={FetchArticles}&query=&fakeid=&type=101_1&free_publish_type=1&sub_action=list_ex&token={token}&lang=zh_CN&f=json&ajax=1");
        var listTask = JsonAsync(session,
            $"/cgi-bin/appmsg?action=list_ex&begin=0&count={FetchArticles}&type=9&query=&fakeid=&token={token}&lang=zh_CN&f=json&ajax=1");
        // The comment threads (留言管理) answer in real time, unlike the daily analysis pipeline: per article, the
        // comments and replies with the author's read position, which is what the unread badge counts. Two pages
        // cover forty articles.
        var comment0Task = JsonAsync(session,
            $"/misc/appmsgcomment?action=list_latest_comment&begin=0&count=20&token={token}&lang=zh_CN&f=json&ajax=1");
        var comment1Task = JsonAsync(session,
            $"/misc/appmsgcomment?action=list_latest_comment&begin=20&count=20&token={token}&lang=zh_CN&f=json&ajax=1");
        var pending = new List<Task> { homeTask, homeJsonTask, summaryTask, totalsTask, publishTask, listTask, comment0Task, comment1Task };
        await Task.WhenAll(pending);

        // 2. Today's follower count: the home page prints it next to "总用户数", the only live number here; when the
        //    build fills that label from script, the same page's XHR carries it as a field instead.
        var followers = previous?.Followers ?? 0;
        var live = false;
        var expired = false;
        var home = await homeTask;
        var homeJson = await homeJsonTask;
        if (home.Text is { } html)
        {
            Remember(html);
            if (SignedOut(html)) expired = true;
            else if (FollowersFromHome(html) is { } count)
            {
                followers = count;
                live = true;
            }
        }
        var script = HomeCounts(homeJson);
        if (!live && script.Followers is { } fromScript)
        {
            followers = fromScript;
            live = true;
        }
        lock (Gate) HomeReport = HomeReportFor(home.Text, homeJson);

        // 3. The seven-day total, for the trend and a follower count when the home page did not give one.
        var points = new List<(string Date, long Total)>();
        foreach (var item in Objects(await totalsTask))
        {
            if (Str(item, "ref_date", "date") is not { } date) continue;
            if (Num(item, "cumulate_user", "total_user", "user_count", "total") is not { } total) continue;
            points.Add((date, total));
        }
        points.Sort((a, b) => string.CompareOrdinal(a.Date, b.Date));
        if (!live && points.Count > 0) followers = (int)Math.Min(points[^1].Total, int.MaxValue);
        var trend = points.Select(p => (object)new { date = p.Date, total = p.Total }).ToList();

        // 4. Yesterday's follows and unfollows. The backend answers one row per channel, so the last day is summed —
        //    and so is the running total it carries, which is a second way to the follower count.
        // A number the backend did not answer with is unknown, not zero: the panel prints a dash for null and a 0 for
        // nothing else, so the two cases must not arrive as the same value.
        long newSum = 0, cancelSum = 0;
        var sawNew = false;
        var sawCancel = false;
        var rows = Objects(await summaryTask);
        var lastDay = rows.Select(r => Str(r, "ref_date", "date")).Max();
        if (lastDay is not null)
        {
            long running = 0;
            var sawRunning = false;
            foreach (var row in rows.Where(r => Str(r, "ref_date", "date") == lastDay))
            {
                if (Num(row, "new_user", "new_users", "increase_user") is { } arrived)
                {
                    newSum += arrived;
                    sawNew = true;
                }
                if (Num(row, "cancel_user", "cancel_users", "decrease_user") is { } left)
                {
                    cancelSum += left;
                    sawCancel = true;
                }
                if (Num(row, "cumulate_user", "total_user") is { } total)
                {
                    running += total;
                    sawRunning = true;
                }
            }
            if (!live && sawRunning) followers = (int)Math.Min(running, int.MaxValue);
        }
        // The user analysis page answers an empty body to a personal account, so yesterday's numbers come from the
        // home page's own script when that is all there is — and yesterday's reads, shares and new followers are
        // there too, in the same block.
        int? newUsers = sawNew ? (int)Math.Min(newSum, int.MaxValue) : null;
        int? cancelled = sawCancel ? (int)Math.Min(cancelSum, int.MaxValue) : null;
        if (newUsers is null && script.Gained is { } gained) newUsers = (int)Math.Min(gained, int.MaxValue);
        if (cancelled is null && script.Lost is { } lost) cancelled = (int)Math.Min(lost, int.MaxValue);

        // 5. The latest articles, newest first, 发布 and 群发 merged. Each row's own numbers are used when they are
        //    there; 内容分析 fills in what a row does not carry — for a 发布-only account it is the only page that
        //    counts reads at all, because a publish row has no numbers and the 群发 list is empty.
        var published = Published(await publishTask, await listTask).OrderByDescending(a => a.At).ToList();

        // That page lists only articles published inside the window it is asked for, so the window is wide enough to
        // hold the newest article: a month at least, a quarter at most, which is as far back as it answers.
        var since = DateTime.Now.AddDays(-30);
        if (published.Count > 0 && published[^1].At > 0)
        {
            var oldest = DateTimeOffset.FromUnixTimeMilliseconds(published[^1].At).LocalDateTime;
            if (oldest < since) since = oldest;
        }
        var floor = DateTime.Now.AddDays(-90);
        if (since < floor) since = floor;

        // 6. The per-article numbers, from the console's 统计 → 内容分析 pages, which a personal account answers even
        //    though the platform's data APIs are closed to it. The list names every article in the window with its
        //    msgid; the detail page of one msgid carries that article's full counts, printed in the page's markup by
        //    the server. The list has two spellings — the new table's answer and the flat rows the older table read —
        //    and which one answers depends on the account, so both are asked and merged by msgid.
        var from = new DateTimeOffset(since.Date, TimeZoneInfo.Local.GetUtcOffset(since.Date));
        // The console's own table asks for ten rows at a time; both spellings keep that shape.
        var newListTask = JsonAsync(session,
            $"/misc/appmsganalysis?action=get_article_total&begin_timestamp={from.ToUnixTimeSeconds()}" +
            $"&end_timestamp={DateTimeOffset.Now.ToUnixTimeSeconds()}&offset=0&size=10&publish_list_type=0" +
            $"&token={token}&lang=zh_CN&f=json&ajax=1");
        // The dates are compact (20261127): a dashed date is answered with an "invalid args" refusal.
        var oldListTask = PostJsonAsync(session, "/misc/datacubequery", new Dictionary<string, string>
        {
            ["action"] = "query",
            ["busi"] = "3",
            ["tmpl"] = "17",
            ["args"] = $"{{\"begin_date\":\"{Day(since).Replace("-", "")}\"," +
                       $"\"end_date\":\"{Day(DateTime.Now).Replace("-", "")}\",\"offset\":0,\"size\":10}}",
            ["token"] = token,
            ["lang"] = "zh_CN",
            ["f"] = "json",
            ["ajax"] = "1",
        });
        await Task.WhenAll(newListTask, oldListTask);
        var newList = AnalysisRows(newListTask.Result);
        var oldList = AnalysisRows(oldListTask.Result);
        var seenMsgids = new HashSet<string>(StringComparer.Ordinal);
        var analysisRows = newList.Concat(oldList).Where(row => seenMsgids.Add(row.Msgid)).ToList();
        var listFrom = (newList.Count > 0, oldList.Count > 0) switch
        {
            (true, true) => "both",
            (true, false) => "get_article_total",
            (false, true) => "datacubequery",
            _ => "none",
        };

        // 7. One detail page per article: the full counts (reads, likes, 在看, shares, comments) are printed in the
        //    page's markup, and no list of the console carries them all. An article's msgid is its own aid when that
        //    has the shape, else the analysis list matches it by title; an article published today is skipped, since
        //    the console produces one day's numbers from the day after publication on.
        var detailTasks = new List<Task<(RawArticle Article, DetailStats? Stats, string Raw)>>();
        foreach (var article in published)
        {
            if (detailTasks.Count >= MaxDetails) break;
            var row = MatchAnalysis(analysisRows, article);
            var msgid = row is { Msgid.Length: > 0 } listed ? listed.Msgid
                : MsgidShape().IsMatch(article.Aid) ? article.Aid : "";
            if (msgid.Length == 0) continue;
            var at = row is { Refdate: > 0 } ? row.Refdate : article.At;
            var day = at > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime : DateTime.Now;
            if (day.Date >= DateTime.Now.Date) continue;
            detailTasks.Add(DetailAsync(session, token, article, msgid,
                day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
        }
        await Task.WhenAll(detailTasks);
        // Keyed by title and kind, not by title alone: an article and a picture post can share a title, and their
        // detail pages are different answers.
        var details = new Dictionary<(string, long), (DetailStats? Stats, string Raw)>();
        foreach (var task in detailTasks)
        {
            var (article, stats, raw) = task.Result;
            details[(article.Title, article.ShowType)] = (stats, raw);
        }

        // The unread comments and replies, per article (keyed by appmsgid) and in total, from the comment threads.
        var perArticle = new Dictionary<string, long>(StringComparer.Ordinal);
        var unreadComments = UnreadComments(await comment0Task, perArticle)
            + UnreadComments(await comment1Task, perArticle);

        lock (Gate)
        {
            AnalysisReport = new
            {
                from = Day(since),
                endpoint = listFrom,
                rows = analysisRows.Count,
                // The first keys say whether the rows are articles at all; the sample says how the numbers are named.
                keys = analysisRows.Take(12).Select(row => $"{row.Title} → {row.Msgid}").ToArray(),
                sample = analysisRows.Count == 0
                    ? ""
                    : $"read {analysisRows[0].Read} | share {analysisRows[0].Share} | sharers {analysisRows[0].Sharers} | gained {analysisRows[0].Gained} | {analysisRows[0].Refdate}",
            };
            var answered = detailTasks.Select(task => task.Result).Where(pair => pair.Stats is not null).ToList();
            DetailReport = new
            {
                asked = detailTasks.Count,
                ok = answered.Count,
                missing = detailTasks.Select(task => task.Result)
                    .Where(pair => pair.Stats is null).Take(3).Select(pair => pair.Article.Title).ToArray(),
                sample = answered.Count == 0 ? "" : Short(answered[0].Raw, 400),
            };
        }

        var articles = new List<object>();
        foreach (var article in published)
        {
            var (detail, _) = details.TryGetValue((article.Title, article.ShowType), out var onFile) ? onFile : (null, "");
            var row = MatchAnalysis(analysisRows, article);
            articles.Add(new
            {
                title = article.Title,
                url = article.Url,
                at = article.At,
                // The console's content kind: an article or a picture post (贴图), which the panel labels.
                kind = KindOf(article.ShowType != 0 ? article.ShowType : row?.ShowType ?? 0),
                // The detail page is the most specific answer, the analysis list the next, a publish row's own
                // number the last. Null means no page answered with the count at all — an article published today
                // has none yet — and a 0 that a page did answer with is a real zero the panel prints as 0.
                read = detail?.Read ?? row?.Read ?? ZeroAsUnknown(article.Read),
                like = detail?.Like ?? ZeroAsUnknown(article.Like),
                recommend = detail?.Wow ?? ZeroAsUnknown(article.Recommend),
                comments = detail?.Comments ?? ZeroAsUnknown(article.Comments),
                // Times from the detail page (the people count lives in Sharers), the analysis list's own number
                // as the fallback — the older flat list answers times, the newer one only people.
                share = detail?.Share ?? row?.Share,
                shares = row?.Sharers,
                // The quality metrics a tap on the row expands: the share of readers who finished, the seconds a
                // reader spent, and the follows the read brought in (the analysis list answers the same metric).
                follows = detail?.Follows ?? row?.Gained,
                finishRate = detail?.FinishRatio,
                avgRead = detail?.AvgReadTime,
                // Unread comments and replies of this article, from the comment threads (0 hides the group).
                newComments = perArticle.TryGetValue(article.Aid.Split('_')[0], out var newCommentsCount)
                    ? newCommentsCount : 0,
            });
        }

        var state = expired ? "expired"
            : articles.Count > 0 ? (followers > 0 ? "ok" : "partial")
            : followers > 0 ? "partial" : "error";
        var error = expired ? "Signed out: paste a fresh cookie in Settings"
            : state == "error" && missing.Length > 0
                ? $"No answer from the backend, and the cookie has no {string.Join(", ", missing)}"
            : state == "error" ? "No answer from the backend: check the cookie and token"
            : state == "partial" ? followers == 0
                ? "The follower total is not in any page the backend answered"
                : "Some numbers are unavailable" : null;

        // A session that ended, or a backend that answered nothing usable, keeps the last good numbers on the panel and
        // says why: a stale count beats an empty widget, and the widget marks stale numbers.
        if ((state is "expired" or "error") && previous is { } last)
            return last with { State = state, Error = error };
        return new Snapshot(state, live, followers, newUsers, cancelled, script.Reads, script.Shares, unreadComments,
            now, error, trend, articles);
    }

    /// <summary>The follower total in the home page: the number nearest the "总用户数" label first (a build may print
    /// it above the label or after it), then the overview strip, then the label itself, then the account header, then
    /// an inline object. Null means the markup simply does not carry it and the page's script fills it later.</summary>
    internal static int? FollowersFromHome(string html)
    {
        if (BesideLabel(html) is { } beside) return beside;

        var strip = OverviewNumber().Matches(html);
        foreach (Match match in strip)
        {
            // The label belongs to the number just before it, so the window ends at the next number, not after it:
            // otherwise the first "0" would find the label 180 characters down the strip and report itself.
            var after = html[(match.Index + match.Length)..];
            var next = after.IndexOf("__desc", StringComparison.Ordinal);
            if (next >= 0) after = after[..next];
            if (after.Length > 160) after = after[..160];
            if (!after.Contains("总用户数", StringComparison.Ordinal)) continue;
            if (Positive(match.Groups[1].Value) is { } total) return total;
        }
        if (strip.Count >= 3 && Positive(strip[2].Groups[1].Value) is { } third) return third;

        foreach (var pattern in new[] { HeaderNumber(), TotalUserCount() })
            if (pattern.Match(html) is { Success: true } hit && Positive(hit.Groups[1].Value) is { } count)
                return count;
        return null;
    }

    /// <summary>
    /// The number sitting nearest the label, on either side, inside one element's reach. The console's overview item
    /// prints the number in an element above the label; other builds print the label first. Anything further than a
    /// short span away belongs to a different metric, so it is not the total — and a number that only arrives after
    /// the label's element has closed is the next metric's, which is why that side is held to a stricter rule.
    /// </summary>
    private static int? BesideLabel(string html)
    {
        const string label = "总用户数";
        const int reach = 120;
        const int leftClosest = 90;
        const int rightClosest = 40;
        for (var i = html.IndexOf(label, StringComparison.Ordinal); i >= 0;
             i = html.IndexOf(label, i + label.Length, StringComparison.Ordinal))
        {
            var left = html[Math.Max(0, i - reach)..i];
            var right = html[(i + label.Length)..Math.Min(html.Length, i + label.Length + reach)];
            var before = AnyNumber().Matches(left).LastOrDefault();
            var after = AnyNumber().Matches(right).FirstOrDefault();
            var leftGap = before is null ? int.MaxValue : i - (i - left.Length + before.Index + before.Length);
            if (leftGap <= leftClosest && Positive(before!.Value) is { } above) return above;
            // After the label, only a number in the same run of markup counts: once a new element with its own class
            // has opened, the number that follows belongs to that element, not to this label.
            if (after is null || after.Index > rightClosest) continue;
            if (right[..after.Index].Contains("class=", StringComparison.Ordinal)) continue;
            if (Positive(after.Value) is { } below) return below;
        }
        return null;
    }

    /// <summary>The same total as a field of the answer the page's own script reads, when the markup is a shell.</summary>
    internal static int? FollowersFromJson(JsonElement? root) => HomeCounts(root).Followers;

    /// <summary>What the home page's script fills in: the total printed beside 总用户数, and yesterday's follows and
    /// unfollows. The markup carries the label and a template placeholder (<c>{{cgiData.total_friend_cnt}}</c>), so
    /// this answer is the only place the numbers exist.</summary>
    internal static HomeNumbers HomeCounts(JsonElement? root)
    {
        if (root is not { ValueKind: JsonValueKind.Object }) return new HomeNumbers(null, null, null);
        var total = Find(root.Value,
            ["total_friend", "total_user", "total_fans", "fans_count", "fans_num", "user_count", "subscriber", "follower"],
            ["new_", "cancel", "increase", "decrease", "yesterday", "today", "lost", "add_", "netgain"], depth: 3);
        // Yesterday's numbers live in their own block when the build has one; elsewhere they are named the same way,
        // so the block is read first and the whole answer only as a fallback.
        JsonElement? yesterday = root.Value.TryGetProperty("yesterday_summary", out var block)
            && block.ValueKind == JsonValueKind.Object ? block : null;
        // "subscribe" is how the block names a new follower; "unsubscribe" is the opposite, so a name carrying "un" is
        // never the gained side.
        var gained = (yesterday is { } y
                ? Find(y, ["new_friend", "new_user", "increase_user", "subscribe"], ["un"], 3)
                : null)
            ?? Find(root.Value, ["new_friend", "new_user", "increase_user"], ["total", "cumulate"], depth: 3);
        var lost = (yesterday is { } z
                ? Find(z, ["cancel_friend", "lost_friend", "cancel_user", "decrease_user", "unsub"], null, 3)
                : null)
            ?? Find(root.Value, ["cancel_friend", "lost_friend", "cancel_user", "decrease_user", "unsub"],
                ["total", "cumulate"], depth: 3);
        // Yesterday's block carries the account's own traffic: pv is the day's reads, share the day's shares. Both
        // are asked for by name with their "_analysis" siblings excluded, because those are objects, not counts.
        var reads = yesterday is { } r ? Find(r, ["pv"], ["analysis", "rate"], 2) : null;
        var shares = yesterday is { } sh ? Find(sh, ["share"], ["analysis"], 2) : null;
        return new HomeNumbers(
            total is > 0 and <= int.MaxValue ? (int)total.Value : null, gained, lost, reads, shares);
    }

    /// <summary>The numbers the home page's script answers with; any of them may be absent.</summary>
    internal sealed record HomeNumbers(int? Followers, long? Gained, long? Lost, long? Reads = null, long? Shares = null);

    /// <summary>One row of the 内容分析 article table: the article's msgid, its publication day and the counts the
    /// list itself carries. The newer table answers <c>read_user</c>/<c>share_user</c> — people, so they fill
    /// <c>Read</c> and <c>Sharers</c>; the older flat one answers <c>total_pv</c>/<c>total_share</c> — times, so
    /// they fill <c>Read</c> and <c>Share</c>. Either way one of the two share fields stays null, and the panel
    /// never reads one unit as the other. <c>ShowType</c> is the console's content kind (<c>item_show_type</c>:
    /// 0 article, 8 picture post).</summary>
    internal sealed record AnalysisRow(string Title, string Msgid, long Refdate, long Read, long? Share, long? Sharers,
        long Gained, long ShowType = 0);

    /// <summary>One article's full counts, from its detail page. Any of them null when the page did not answer with
    /// it: a page without the block at all means the article's data has not been produced yet. <c>FinishRatio</c> is
    /// the share of readers who finished the piece (0–1) and <c>AvgReadTime</c> the mean seconds a reader spent.</summary>
    internal sealed record DetailStats(long? Read, long? Like, long? Wow, long? Share, long? Comments, long? Follows,
        double? FinishRatio = null, long? AvgReadTime = null);

    /// <summary>
    /// The rows of the 内容分析 article list, in either shape the console answers with: the new table nests its rows
    /// as <c>{key,value}</c> pair lists under <c>body.tables[].lines[].fields</c>, which the object search cannot
    /// reach from the root, so that path is walked by name; the older <c>datacubequery</c> answers flat rows in
    /// <c>data[]</c>, which the search does reach. A row is kept only when it names a title and a msgid — anything
    /// else on the answer (totals, configuration) has neither.
    /// </summary>
    internal static List<AnalysisRow> AnalysisRows(JsonElement? root)
    {
        var found = new List<AnalysisRow>();
        if (root is not { ValueKind: JsonValueKind.Object } answer) return found;

        // The new table's own path, asked for by name: every other object on the answer is totals or configuration.
        if (answer.TryGetProperty("body", out var body) && body.TryGetProperty("tables", out var tables)
            && tables.ValueKind == JsonValueKind.Array)
            foreach (var table in tables.EnumerateArray())
                if (table.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
                    foreach (var line in lines.EnumerateArray())
                        if (line.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                            ReadFieldRow(fields, found);

        // The older spelling's rows, and the new spelling's too should the console move theirs to an array again.
        foreach (var row in Objects(answer))
        {
            if (row.TryGetProperty("fields", out var ownFields) && ownFields.ValueKind == JsonValueKind.Array)
                ReadFieldRow(ownFields, found);
            else if (Str(row, "title") is { } title && Str(row, "msgid") is { } id)
                found.Add(new AnalysisRow(title, id,
                    DayMilliseconds(Str(row, "refdate", "ref_date")),
                    Num(row, "total_pv", "read_user") ?? 0,
                    Num(row, "total_share"),
                    null,
                    Num(row, "total_read_finish", "read_subscribe_user") ?? 0,
                    Num(row, "item_show_type") ?? 0));
        }

        // Both spellings can answer; a msgid keeps the row it first got, so the newer table wins where both have one.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return found.Where(row => seen.Add(row.Msgid)).ToList();
    }

    /// <summary>One new-shape row: a list of <c>{key,value}</c> pairs, reduced by the key's name.</summary>
    private static void ReadFieldRow(JsonElement fields, List<AnalysisRow> found)
    {
        string? title = null, msgid = null, refdate = null;
        var read = 0L;
        long? sharers = null;
        var gained = 0L;
        var showType = 0L;
        foreach (var pair in fields.EnumerateArray())
        {
            var key = Str(pair, "key");
            var value = Str(pair, "value") ?? "";
            switch (key)
            {
                case "title": title = value; break;
                case "msgid": msgid = value; break;
                case "ref_date": refdate = value; break;
                case "read_user": read = ParseCount(value); break;
                case "share_user": sharers = ParseCount(value); break;
                case "read_subscribe_user": gained = ParseCount(value); break;
                case "item_show_type": showType = ParseCount(value); break;
            }
        }
        if (title is not null && msgid is not null)
            found.Add(new AnalysisRow(title, msgid, DayMilliseconds(refdate), read, null, sharers, gained, showType));
    }

    /// <summary>The analysis row of one article: the same msgid first, then the same title and kind with the
    /// publication day nearest the article's own — a title can repeat (even across kinds), and a re-publication
    /// must not take the first row's counts.</summary>
    internal static AnalysisRow? MatchAnalysis(List<AnalysisRow> rows, RawArticle article)
    {
        AnalysisRow? best = null;
        var bestGap = long.MaxValue;
        foreach (var row in rows)
        {
            long gap;
            if (article.Aid.Length > 0 && row.Msgid == article.Aid) gap = 0;
            else if (row.Title != article.Title) continue;
            // An article and a picture post can share a title: the twin of another kind is another post.
            else if (row.ShowType != article.ShowType) continue;
            else if (row.Refdate > 0 && article.At > 0) gap = Math.Abs(row.Refdate - article.At);
            else gap = long.MaxValue / 2;
            if (gap < bestGap)
            {
                bestGap = gap;
                best = row;
            }
        }
        return best;
    }

    /// <summary>The kind of content a row stands for, by the console's <c>item_show_type</c>: 0 is an article and 8
    /// a picture post (贴图); anything else the console adds later reads as an article until it is named.</summary>
    internal static string KindOf(long showType) => showType == 8 ? "image" : "article";

    /// <summary>A publication day ("2026-11-27" or "20261127") as milliseconds, 0 when the row carried none.</summary>
    private static long DayMilliseconds(string? day)
    {
        if (day is not { Length: >= 8 }) return 0;
        var compact = day.Replace("-", "");
        if (!DateTime.TryParseExact(compact, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date)) return 0;
        return new DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset(date)).ToUnixTimeMilliseconds();
    }

    private static long ParseCount(string value) =>
        long.TryParse(value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : 0;

    /// <summary>A nested numeric property as a double (rates and averages are fractions, not counts), by exact name.</summary>
    private static double? Double(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var d)) return d;
        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    /// <summary>
    /// One article's numbers, which its detail page prints in its own markup — the server fills the object in before
    /// the page goes out, so no script run is needed to read it. The block sits deep in the page, well past what the
    /// raw debug keeps, so its head is reported too. Null when the page carries no block: an article whose data has
    /// not been produced yet answers the shell, which says so in words the debug's raw keeps.
    /// </summary>
    internal static DetailStats? DetailNumbers(string html)
    {
        var (stats, _) = ExtractArticleData(html);
        return stats;
    }

    private static (DetailStats? Stats, string Raw) ExtractArticleData(string html)
    {
        var at = html.IndexOf("\"article_data_new\":", StringComparison.Ordinal);
        if (at < 0) return (null, "");
        var json = BalancedObject(html, at + "\"article_data_new\":".Length);
        if (json is null) return (null, "");
        try
        {
            using var document = JsonDocument.Parse(json);
            var block = document.RootElement;
            return (new DetailStats(
                    Num(block, "read_pv"),
                    // 点赞 and 在看 (wow) are both "likes" to the console; the pair is told apart by its own names.
                    Num(block, "like_cnt"),
                    Num(block, "zaikan_cnt", "old_like_cnt"),
                    Num(block, "share_pv"),
                    Num(block, "comment_cnt"),
                    Num(block, "follow_after_read_uv"),
                    Double(block, "finished_read_pv_ratio"),
                    Num(block, "avg_article_read_time")),
                json);
        }
        catch (JsonException)
        {
            return (null, json);
        }
    }

    /// <summary>The JSON object that starts at <paramref name="start"/>, balanced over strings and escapes: the page's
    /// own tail would end a lazy scan at the first brace inside a title.</summary>
    private static string? BalancedObject(string text, int start)
    {
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        if (start >= text.Length || text[start] != '{') return null;
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
            }
            else if (c == '"') inString = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return text[start..(i + 1)];
        }
        return null;
    }

    /// <summary>One article's detail page, asked for by its msgid and publication day. The numbers come back printed
    /// in the page; a shell without them keeps the article but no counts, and the shell itself is kept for debug.</summary>
    private static async Task<(RawArticle Article, DetailStats? Stats, string Raw)> DetailAsync(WebSession session,
        string token, RawArticle article, string msgid, string day)
    {
        var page = await GetAsync(session,
            $"/misc/appmsganalysis?action=detailpage&msgid={Uri.EscapeDataString(msgid)}&publish_date={day}&type=int&token={token}&lang=zh_CN",
            xhr: false);
        if (page.Text is not { } html || SignedOut(html)) return (article, null, "");
        var (stats, raw) = ExtractArticleData(html);
        return (article, stats, raw);
    }

    /// <summary>A count a publish row carries as 0 because it carries none at all reads as unknown: with the detail
    /// and analysis pages answering, a real 0 comes from a page that said so, not from a missing field.</summary>
    private static long? ZeroAsUnknown(long count) => count > 0 ? count : null;

    /// <summary>The answer of the older spelling of the analysis list, which asks with a POST form where the newer
    /// one takes query parameters.</summary>
    private static async Task<JsonElement?> PostJsonAsync(WebSession session, string path,
        Dictionary<string, string> form)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Origin + path);
            request.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
            request.Headers.TryAddWithoutValidation("Referer", session.Referer);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            // The console's own script asks with these; without them some /misc/ paths answer the shell.
            request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            request.Content = new FormUrlEncodedContent(form);
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Probe(path, new Page(text, (int)response.StatusCode,
                response.Content.Headers.ContentType?.MediaType ?? "", text.Length));
            if (text is not { Length: > 0 } body || SignedOut(body)) return null;
            Remember(body);
            try
            {
                using var document = JsonDocument.Parse(body);
                return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                    ? document.RootElement.Clone()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            Probe(path, new Page(null, 0, "timeout", 0));
            return null;
        }
    }

    /// <summary>The head of a long string, for a debug report that has to stay readable.</summary>
    private static string Short(string text, int length) => text.Length > length ? text[..length] + "…" : text;

    private static int? Positive(string text) =>
        int.TryParse(text.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        && value > 0 ? value : null;

    /// <summary>What the home page offered, without its text: the label, the strip's numbers, the two other spellings,
    /// the markup around the label and the numeric fields of the page's own XHR. A follower count that stays zero is
    /// then one look away from its cause instead of one guess away.</summary>
    private static object HomeReportFor(string? html, JsonElement? script)
    {
        var numbers = new List<string>();
        var at = html?.IndexOf("总用户数", StringComparison.Ordinal) ?? -1;
        if (html is not null)
            foreach (Match match in OverviewNumber().Matches(html)) numbers.Add(match.Groups[1].Value);
        return new
        {
            totalUsersLabel = at >= 0,
            overviewNumbers = numbers,
            userNumBlock = html is not null && HeaderNumber().IsMatch(html),
            bootstrapCount = html is not null && TotalUserCount().IsMatch(html),
            // 300 characters each way: enough to see which element holds the number, or that none does.
            around = html is null || at < 0 ? "" : Squash(html[Math.Max(0, at - 300)..Math.Min(html.Length, at + 300)]),
            xhr = ScriptReport(script),
        };
    }

    /// <summary>The fields of the home page's XHR that could be the total, and its top-level names: the build's own
    /// vocabulary is the only reliable map to a field that was renamed.</summary>
    private static object ScriptReport(JsonElement? root)
    {
        var counts = new List<object>();
        var keys = new List<string>();
        var yesterday = "";
        if (root is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var property in obj.EnumerateObject()) keys.Add(property.Name);
            Collect(obj, "", 0);
            // Yesterday's block is printed whole: the counts above say what it contains, this says how it is shaped.
            if (obj.TryGetProperty("yesterday_summary", out var summary)) yesterday = Short(summary.GetRawText(), 400);
        }
        return new { keys, counts, yesterday };

        void Collect(JsonElement element, string path, int depth)
        {
            if (depth > 2 || counts.Count >= 20) return;
            foreach (var property in element.EnumerateObject())
            {
                var name = path.Length == 0 ? property.Name : path + "." + property.Name;
                if (property.Value.ValueKind == JsonValueKind.Number
                    && Regex.IsMatch(property.Name, "user|fans|num|cnt|count|follow|friend|gain", RegexOptions.IgnoreCase))
                    counts.Add(new { name, value = property.Value.GetRawText() });
                else if (property.Value.ValueKind == JsonValueKind.Object)
                    Collect(property.Value, name, depth + 1);
            }
        }
    }

    /// <summary>Markup on one line: a debug paste is easier to read when it is not 300 characters of indentation.</summary>
    private static string Squash(string text) =>
        Regex.Replace(text.Replace('\n', ' ').Replace('\r', ' '), @"\s{2,}", " ").Trim();

    private static string Day(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A pasted cookie, cleaned: what to send, the field names it carried, and what it looked like.</summary>
    internal sealed record PastedCookie(string Header, string[] Names, int Attributes, bool Reply);

    /// <summary>
    /// The pasted cookie, made safe to send. People copy the whole header line ("Cookie: …"), a value that DevTools
    /// wrapped over several lines, or a whole Headers panel where the reply's <c>Set-Cookie</c> sits above the request's
    /// <c>Cookie</c> — all of which reach the server as a header the console cannot read, and it answers
    /// "invalid session", the same answer a genuinely expired session gets. <c>Set-Cookie</c> is skipped when looking
    /// for the request line (it contains the word "cookie" too), and a reply's attributes are dropped and counted.
    /// </summary>
    internal static PastedCookie ParseCookie(string pasted)
    {
        var block = pasted.Replace('\u00a0', ' ').Replace("\r\n", "\n").Replace('\r', '\n').Trim();

        // The value of the request's Cookie line, when the paste is a header block; the text itself otherwise.
        var body = block;
        var reply = false;
        for (var i = block.IndexOf("cookie:", StringComparison.OrdinalIgnoreCase); i >= 0;
             i = block.IndexOf("cookie:", i + 7, StringComparison.OrdinalIgnoreCase))
        {
            if (i >= 4 && block.AsSpan(i - 4, 4).Equals("set-", StringComparison.OrdinalIgnoreCase))
            {
                reply = true;
                continue;
            }
            // The value may be wrapped over indented lines; the first line that reads like "referer: …" ends it.
            var kept = new List<string>();
            foreach (var line in block[(i + 7)..].Split('\n'))
            {
                if (kept.Count > 0 && HeaderLine(line)) break;
                kept.Add(line);
            }
            body = string.Join(" ", kept);
            break;
        }

        body = body.Replace('\n', ' ').Replace('\t', ' ').Trim();
        var pairs = new List<string>();
        var names = new List<string>();
        var attributes = 0;
        foreach (var part in body.Split(';'))
        {
            var pair = part.Trim().Trim('"', '\'');
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            var name = pair[..eq].Trim();
            // A name holding a URL or query character means the paste was a link or a curl line, not a cookie header.
            if (name.Length == 0 || name.Length > 64 || name.Any(c => char.IsWhiteSpace(c) || ":/?&=\"'<>,".Contains(c)))
                continue;
            // A reply's attributes are not cookies: sending them would only add noise to the header.
            if (SetCookieAttributes.Contains(name))
            {
                attributes++;
                continue;
            }
            pairs.Add(pair);
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }
        return new PastedCookie(string.Join("; ", pairs), [.. names], attributes, reply);
    }

    /// <summary>True when a line starts another header ("referer: …") rather than continuing a wrapped value.</summary>
    private static bool HeaderLine(string line)
    {
        if (line.Length == 0 || char.IsWhiteSpace(line[0]) || !char.IsLetter(line[0])) return false;
        var colon = line.IndexOf(':');
        if (colon < 1 || colon > 40) return false;
        for (var i = 1; i < colon; i++)
            if (!char.IsLetterOrDigit(line[i]) && line[i] != '-') return false;
        return true;
    }

    private static Task<Page> HomeAsync(WebSession session, string path) => GetAsync(session, path, xhr: false);

    private static async Task<Page> GetAsync(WebSession session, string path, bool xhr)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Origin + path);
            request.Headers.TryAddWithoutValidation("Cookie", session.Cookie);
            request.Headers.TryAddWithoutValidation("Referer", session.Referer);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            if (xhr)
            {
                // The console's own script asks with these; without them some /cgi-bin/ paths answer the shell.
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
                request.Headers.TryAddWithoutValidation("Accept", "*/*");
            }
            else
            {
                request.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,*/*;q=0.8");
            }
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            var page = new Page(text, (int)response.StatusCode, response.Content.Headers.ContentType?.MediaType ?? "", text.Length);
            Probe(path, page);
            return page;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            Probe(path, new Page(null, 0, "timeout", 0));
            return new Page(null, 0, "timeout", 0);
        }
    }

    /// <summary>What one request came back with, without the token: a wrong path shows up as html where json was due.</summary>
    private static void Probe(string path, Page page)
    {
        var asked = Uri.UnescapeDataString(path);
        asked = Regex.Replace(asked, @"token=\d+", "token=*");
        var action = Regex.Match(asked, @"action=(\w+)");
        var name = asked.Split('?')[0] + (action.Success ? "?" + action.Groups[1].Value : "");
        var text = page.Text?.TrimStart();
        var kind = string.IsNullOrWhiteSpace(text) ? "empty"
            : text![0] == '<' ? "html"
            : text[0] is '{' or '[' ? "json" : "text";
        // The backend's own verdict: 0 is fine, anything else explains a page that answered the shell or a refusal,
        // which is the difference between "renamed field" and "this account may not read it".
        var verdict = text is null ? null : Regex.Match(text, @"""ret""\s*:\s*(-?\d+)");
        var ret = verdict is { Success: true }
            && long.TryParse(verdict.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                ? code
                : (long?)null;
        var entry = new { path = name, status = page.Status, type = page.Type, bytes = page.Bytes, kind, ret };
        lock (Gate)
        {
            // One entry per page name: the article detail pages share a path and would flood the list with ten
            // identical rows; the detail report below says how many of them answered with numbers.
            if (Probes.Count < ProbeKeep && ProbeNames.Add(name)) Probes.Add(entry);
        }
    }

    private static async Task<JsonElement?> JsonAsync(WebSession session, string path)
    {
        var page = await GetAsync(session, path, xhr: true);
        if (page.Text is not { } text) return null;
        Remember(text);
        if (SignedOut(text)) return null;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? document.RootElement.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The first path that answers a JSON object the backend did not refuse; the others are not asked.</summary>
    private static async Task<JsonElement?> FirstJsonAsync(WebSession session, params string[] paths)
    {
        foreach (var path in paths)
        {
            if (await JsonAsync(session, path) is not { ValueKind: JsonValueKind.Object } root) continue;
            if (Ret(root) is 0 or null) return root;
        }
        return null;
    }

    /// <summary>The backend's own verdict on a request, when it bothered to give one.</summary>
    private static long? Ret(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("base_resp", out var answer)
        && answer.ValueKind == JsonValueKind.Object
            ? Num(answer, "ret")
            : Num(root, "ret");

    /// <summary>The backend answers a session it no longer accepts with a login page or a redirect status.</summary>
    private static bool SignedOut(string text) =>
        text.Contains("请重新登录", StringComparison.Ordinal) || text.Contains("登录超时", StringComparison.Ordinal)
        || text.Contains("login_frame", StringComparison.Ordinal) || text.Contains("扫码登录", StringComparison.Ordinal)
        || text.Contains("\"ret\":200003", StringComparison.Ordinal);

    private static void Remember(string text)
    {
        var kept = text.Length > RawChars ? text[..RawChars] + "…" : text;
        lock (Gate)
        {
            if (Raw.Count < RawKeep && !Raw.Contains(kept)) Raw.Add(kept);
        }
    }

    /// <summary>One published article as the console's list knows it. <c>Aid</c> is the console's own id
    /// (<c>2247484133_1</c>); 内容分析 keys its rows by it when it does not repeat the title. <c>ShowType</c> is the
    /// content kind (<c>item_show_type</c>: 0 article, 8 picture post) — an article and a picture post can share a
    /// title, and they are different posts.</summary>
    internal sealed record RawArticle(string Title, string Url, long At, long Read, long Like, long Recommend, long Comments,
        string Aid = "", long ShowType = 0);

    /// <summary>
    /// The published articles, in the order the lists gave them. <c>appmsgpublish</c> nests two JSON strings —
    /// <c>publish_page</c> → <c>publish_list[].publish_info</c> → <c>appmsgex[]</c> — and carries 发布 rows, whose
    /// numbers are often absent; the older <c>appmsg</c> list carries the 群发 rows, where the numbers are. Both are
    /// merged, the same title counted once. A 发表记录 row that stands for one article prints that article's numbers
    /// on the row itself, outside <c>publish_info</c>, so the row is read too.
    /// </summary>
    internal static List<RawArticle> Published(JsonElement? publish, JsonElement? legacy)
    {
        var found = new List<RawArticle>();
        foreach (var page in Nested(publish, "publish_page"))
            foreach (var batch in Objects(page))
            {
                Remember(GroupKeys, batch);
                var articles = new List<JsonElement>();
                foreach (var info in Nested(batch, "publish_info")) articles.AddRange(Objects(info));
                // Only a single-article row carries that article's numbers; on a multi-article send they are the
                // send's totals and giving them to each article would multiply them.
                var group = articles.Count == 1 ? Numbers(batch, null) : null;
                foreach (var article in articles) Add(article, group);
            }
        foreach (var article in Objects(legacy))
        {
            Remember(ListKeys, article);
            Add(article, null);
        }
        return found;

        void Add(JsonElement article, Tally? fallback)
        {
            if (Str(article, "title", "appmsg_title") is not { } title) return;
            // The field names of a row change between builds; the first row's names are the whole diagnosis when a
            // number does not show up, so they are kept for ?debug=1.
            Remember(ArticleKeys, article);
            var numbers = Numbers(article, fallback);
            var showType = Num(article, "item_show_type") ?? 0;
            var row = new RawArticle(
                title,
                Str(article, "link", "content_url", "url") ?? "",
                (Num(article, "update_time", "create_time", "sent_time", "send_time") ?? 0) * 1000,
                numbers.Read, numbers.Like, numbers.Recommend, numbers.Comments,
                Str(article, "aid", "appmsgid", "msgid") ?? "", showType);
            // The same article answers twice (发布 and 群发) and is counted once — but an article and a picture post
            // can share a title, and they are two posts, so the kind keeps them apart.
            var seen = found.FindIndex(a => a.Title == title && a.ShowType == showType);
            if (seen < 0)
            {
                found.Add(row);
                return;
            }
            // 发布 rows rarely carry numbers and 群发 rows usually do: the same article keeps the row that has them.
            if (found[seen].Read == 0 && row.Read > 0) found[seen] = row;
        }
    }

    /// <summary>One row's four numbers, with the row-level ones used only where its own are missing.</summary>
    private static Tally Numbers(JsonElement element, Tally? fallback) => new(
        Find(element, ReadKeys) ?? fallback?.Read ?? 0,
        Find(element, LikeKeys, LikeAvoid) ?? fallback?.Like ?? 0,
        Find(element, RecommendKeys) ?? fallback?.Recommend ?? 0,
        Find(element, CommentKeys) ?? fallback?.Comments ?? 0);

    private sealed record Tally(long Read, long Like, long Recommend, long Comments);

    /// <summary>Records one row's field names once, for ?debug=1: a renamed field is read from this list.</summary>
    private static void Remember(List<string> keys, JsonElement element)
    {
        lock (Gate)
        {
            if (keys.Count > 0) return;
            foreach (var property in element.EnumerateObject())
                if (!property.Name.StartsWith("appmsg_album", StringComparison.Ordinal))
                    keys.Add(property.Name);
        }
    }

    /// <summary>A property that is itself JSON in a string, as the console's list endpoints send their pages.</summary>
    private static IEnumerable<JsonElement> Nested(JsonElement? root, string name)
    {
        if (root is not { ValueKind: JsonValueKind.Object } obj) yield break;
        if (!obj.TryGetProperty(name, out var value)) yield break;
        if (value.ValueKind == JsonValueKind.Object)
        {
            yield return value;
            yield break;
        }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 1 } text) yield break;
        JsonElement? parsed = null;
        try
        {
            using var document = JsonDocument.Parse(text);
            parsed = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            // Not a page: the list answers an error object instead, and the caller falls back to the other endpoint.
        }
        if (parsed is { } page) yield return page;
    }

    /// <summary>Every object inside any array of the answer, whatever the wrapper is called.</summary>
    private static List<JsonElement> Objects(JsonElement? root)
    {
        var found = new List<JsonElement>();
        if (root is { } value) Walk(value, found);
        return found;
    }

    private static void Walk(JsonElement element, List<JsonElement> found)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object) found.Add(item);
            }
            else if (property.Value.ValueKind == JsonValueKind.Object)
            {
                Walk(property.Value, found);
            }
        }
    }

    private static string? Str(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    private static long? Num(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return null;
    }

    /// <summary>
    /// A number found by the name of the field that carries it, not by the field's position: the console has renamed
    /// <c>read_num</c> and moved the counts into a nested object more than once. Nested objects and stringified JSON
    /// are searched too, two levels deep.
    /// </summary>
    private static long? Find(JsonElement element, string[] tokens, string[]? avoid = null, int depth = 2)
    {
        if (element.ValueKind != JsonValueKind.Object || depth < 0) return null;
        // Direct fields first: a row's own read_num beats a nested object's.
        foreach (var property in element.EnumerateObject())
            if (Matches(property.Name, tokens, avoid) && Number(property.Value) is { } number) return number;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                if (Find(property.Value, tokens, avoid, depth - 1) is { } nested) return nested;
            }
            else if (property.Value.ValueKind == JsonValueKind.String
                     && property.Value.GetString() is { Length: > 1 } text && text[0] == '{')
            {
                try
                {
                    using var document = JsonDocument.Parse(text);
                    if (Find(document.RootElement, tokens, avoid, depth - 1) is { } inside) return inside;
                }
                catch (JsonException)
                {
                    // Not JSON: a description that merely starts with a brace.
                }
            }
        }
        return null;

        static bool Matches(string name, string[] tokens, string[]? avoid)
        {
            var lower = name.ToLowerInvariant();
            if (avoid is not null && avoid.Any(lower.Contains)) return false;
            return tokens.Any(lower.Contains);
        }

        static long? Number(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
            if (value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } text
                && long.TryParse(text.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
            return null;
        }
    }
}
