using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

public sealed class WeChatMpTests
{
    [Fact]
    public void CookieIsSentWithoutTheHeaderNameOrTheLineBreaksDevToolsAdds()
    {
        var cookie = WeChatMp.ParseCookie(
            "Cookie: bizuin=3957726800;\r\n  slave_sid=T2JPTGpn;\n\t slave_user=gh_7669e3acfd02; data_ticket=GySJeDIG;");

        Assert.Equal("bizuin=3957726800; slave_sid=T2JPTGpn; slave_user=gh_7669e3acfd02; data_ticket=GySJeDIG", cookie.Header);
        Assert.Equal(["bizuin", "slave_sid", "slave_user", "data_ticket"], cookie.Names);
        Assert.Equal(0, cookie.Attributes);
        Assert.False(cookie.Reply);
    }

    [Fact]
    public void AWholeHeadersPanelTakesTheRequestCookieLineAndNotTheReplyAboveIt()
    {
        var cookie = WeChatMp.ParseCookie("""
            HTTP/1.1 200 OK
            content-type: application/json
            set-cookie: bizuin=3957726800; Path=/; Expires=Sat, 28 Nov 2027 03:46:03 GMT; HttpOnly
            set-cookie: data_ticket=GySJeDIG; Path=/; Expires=Sat, 28 Nov 2027 03:46:03 GMT; HttpOnly

            accept: */*
            cookie: appmsglist_action_3957726800=card; slave_sid=T2JPTGpn; slave_user=gh_7669e3acfd02
            referer: https://mp.weixin.qq.com/
            """);

        Assert.Equal("appmsglist_action_3957726800=card; slave_sid=T2JPTGpn; slave_user=gh_7669e3acfd02", cookie.Header);
        Assert.Contains("slave_sid", cookie.Names);
        Assert.True(cookie.Reply);
    }

    [Fact]
    public void AReplyIsToldApartFromARequestByItsAttributes()
    {
        var cookie = WeChatMp.ParseCookie(
            "bizuin=3957726800; Path=/; Expires=Sat, 28 Nov 2027 03:46:03 GMT; HttpOnly; Secure");

        Assert.Equal("bizuin=3957726800", cookie.Header);
        Assert.Equal(["bizuin"], cookie.Names);
        // Path and Expires are counted; bare flags (HttpOnly, Secure) carry no "=" and are dropped as malformed parts.
        Assert.Equal(2, cookie.Attributes);
    }

    [Fact]
    public void CookieKeepsTheBase64PaddingThatTheSessionValueEndsWith()
    {
        var cookie = WeChatMp.ParseCookie("slave_sid=abc==; slave_user=gh_1; data_ticket=xyz");

        Assert.Contains("slave_sid=abc==", cookie.Header);
        Assert.Equal(["slave_sid", "slave_user", "data_ticket"], cookie.Names);
    }

    [Fact]
    public void CookieNamesSayNothingWhenThePasteIsNotACookieHeader()
    {
        var cookie = WeChatMp.ParseCookie("  https://mp.weixin.qq.com/cgi-bin/home?t=home/index&token=1396549311  ");

        Assert.Equal("", cookie.Header);
        Assert.Empty(cookie.Names);
    }

    [Fact]
    public void PublishedReadsBothJsonStringsOfThePublishPage()
    {
        var page = """
            {"total_count":2,"publish_list":[
              {"publish_info":"{\"appmsgex\":[{\"title\":\"第一篇\",\"link\":\"https://mp.weixin.qq.com/s/a\",\"update_time\":1700000000,\"read_num\":482}]}"},
              {"publish_info":"{\"appmsgex\":[{\"title\":\"第二篇\",\"link\":\"https://mp.weixin.qq.com/s/b\",\"update_time\":1700100000,\"old_like_num\":3}]}"}
            ]}
            """;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new { base_resp = new { ret = 0 }, publish_page = page }));

        var articles = WeChatMp.Published(document.RootElement, null);

        Assert.Equal(["第一篇", "第二篇"], articles.Select(a => a.Title));
        Assert.Equal(1700000000000, articles[0].At);
        Assert.Equal(482, articles[0].Read);
        Assert.Equal(3, articles[1].Recommend);
    }

    [Fact]
    public void PublishedFallsBackToTheOlderFlatList()
    {
        using var document = JsonDocument.Parse("""
            {"app_msg_list":[{"title":"旧的接口","link":"https://mp.weixin.qq.com/s/c","create_time":1690000000}]}
            """);

        var articles = WeChatMp.Published(null, document.RootElement);

        Assert.Single(articles);
        Assert.Equal("旧的接口", articles[0].Title);
        Assert.Equal(1690000000000, articles[0].At);
    }

    [Fact]
    public void PublishedIgnoresAListThatAnsweredAnErrorInsteadOfAPage()
    {
        using var document = JsonDocument.Parse("""{"base_resp":{"ret":200003,"err_msg":"invalid session"}}""");

        Assert.Empty(WeChatMp.Published(document.RootElement, document.RootElement));
    }

    [Fact]
    public void TheFollowerTotalIsTheOverviewNumberLabelledTotalUsers()
    {
        var html = """
            <div class="weui-desktop-data-overview">
              <div><em class="weui-desktop-data-overview__desc">0</em><span>新消息</span></div>
              <div><em class="weui-desktop-data-overview__desc">3</em><span>新增人数</span></div>
              <div><em class="weui-desktop-data-overview__desc">1,234</em><span>总用户数</span></div>
            </div>
            """;

        Assert.Equal(1234, WeChatMp.FollowersFromHome(html));
    }

    [Fact]
    public void TheFollowerTotalIsFoundWhenTheLabelComesFirstAndWhenItIsEmbeddedInScript()
    {
        Assert.Equal(867, WeChatMp.FollowersFromHome("<p>总用户数</p><p><strong>867</strong></p>"));
        Assert.Equal(42, WeChatMp.FollowersFromHome("""<script>wx.cgiData={"total_user_count":"42"};</script>"""));
    }

    [Fact]
    public void TheFollowerTotalIsTheNumberAboveTheLabelEvenWithoutTheStripClasses()
    {
        // The build the console serves today prints a bare number and a bare label; the strip classes the earlier
        // parse looked for are gone, so a parse tied to them finds nothing.
        var html = """
            <div class="account"><div class="num">2,468</div><div class="title">总用户数</div></div>
            <div class="account"><div class="num">12</div><div class="title">新增人数</div></div>
            """;

        Assert.Equal(2468, WeChatMp.FollowersFromHome(html));
    }

    [Fact]
    public void ALabelWhoseNumberIsFilledInLaterIsNotReadAsSomeOtherNumber()
    {
        // What the console answers when the count comes from script: the label is there, the number is not.
        var html = """
            <div class="account"><div class="num" id="js_total"></div><div class="title">总用户数</div></div>
            <div class="account"><div class="num">12</div><div class="title">新增人数</div></div>
            """;

        Assert.Null(WeChatMp.FollowersFromHome(html));
    }

    [Fact]
    public void TheFollowerTotalIsReadFromTheScriptsOwnAnswer()
    {
        using var answered = JsonDocument.Parse("""
            {"base_resp":{"ret":0},"user_info":{"total_user":"1,234","new_user":3,"cancel_user":1}}
            """);
        using var without = JsonDocument.Parse("""{"base_resp":{"ret":0},"user_info":{"new_user":3}}""");

        Assert.Equal(1234, WeChatMp.FollowersFromJson(answered.RootElement));
        Assert.Null(WeChatMp.FollowersFromJson(without.RootElement));
        Assert.Null(WeChatMp.FollowersFromJson(null));
    }

    [Fact]
    public void TheFollowerTotalIsTheFriendCountTheHomeInfoCarries()
    {
        // The shape the console answers today: the markup holds {{cgiData.total_friend_cnt}}, the number itself only
        // arrives in home_info — and "friend" is not "user", so it is found by that name.
        using var document = JsonDocument.Parse("""
            {"base_resp":{"ret":0},
             "home_info":{"new_friend_cnt":0,"new_msg_cnt":0,"today_friend_netgain":0,"total_friend_cnt":23},
             "yesterday_summary":{"new_friend_cnt":2,"cancel_friend_cnt":1}}
            """);

        Assert.Equal(23, WeChatMp.FollowersFromJson(document.RootElement));
        var counts = WeChatMp.HomeCounts(document.RootElement);
        Assert.Equal(23, counts.Followers);
        // Yesterday's own block wins over the same names elsewhere in the answer.
        Assert.Equal(2, counts.Gained);
        Assert.Equal(1, counts.Lost);
    }

    [Fact]
    public void YesterdaysTrafficComesFromTheHomeScriptsSummaryBlock()
    {
        // The real block, pasted from a personal account's console: pv is the day's reads, share the day's shares and
        // subscribe its new followers. The two *_analysis siblings are objects and must not be mistaken for counts,
        // and "unsubscribe" must never be read as a new follower.
        using var document = JsonDocument.Parse("""
            {"base_resp":{"ret":0},
             "home_info":{"new_friend_cnt":0,"new_msg_cnt":0,"today_friend_netgain":0,"total_friend_cnt":23},
             "yesterday_summary":{"load_done":1,"pv":4738,"pv_analysis":{"change_rate":328,"source":[]},
                                  "share":24,"share_analysis":{"source":[]},"subscribe":4}}
            """);
        using var onlyLost = JsonDocument.Parse("""
            {"yesterday_summary":{"unsubscribe":7,"subscribe":0}}
            """);

        var counts = WeChatMp.HomeCounts(document.RootElement);
        Assert.Equal(23, counts.Followers);
        Assert.Equal(4738, counts.Reads);
        Assert.Equal(24, counts.Shares);
        Assert.Equal(4, counts.Gained);
        // No page of a personal account counts unfollows: absent, not zero.
        Assert.Null(counts.Lost);
        Assert.Equal(0, WeChatMp.HomeCounts(onlyLost.RootElement).Gained);
    }

    [Fact]
    public void APublishRowThatStandsForOneArticleCarriesThatArticlesNumbers()
    {
        // 发表记录 prints the counts on the row above publish_info, not inside the article object.
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            publish_page = """
                {"publish_list":[{"read_num":321,"like_num":7,"old_like_num":2,
                  "publish_info":"{\"appmsgex\":[{\"title\":\"单篇\",\"link\":\"https://mp.weixin.qq.com/s/g\",\"update_time\":1700000000}]}"}]}
                """,
        }));

        var article = WeChatMp.Published(document.RootElement, null).Single();

        Assert.Equal(321, article.Read);
        Assert.Equal(7, article.Like);
        Assert.Equal(2, article.Recommend);
    }

    [Fact]
    public void AMultiArticleSendDoesNotGiveEachArticleTheSendsTotal()
    {
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            publish_page = """
                {"publish_list":[{"read_num":999,
                  "publish_info":"{\"appmsgex\":[{\"title\":\"甲\",\"update_time\":1700000000},{\"title\":\"乙\",\"update_time\":1700000001}]}"}]}
                """,
        }));

        var articles = WeChatMp.Published(document.RootElement, null);

        Assert.Equal(2, articles.Count);
        Assert.All(articles, a => Assert.Equal(0, a.Read));
    }

    [Fact]
    public void NoFollowerTotalIsInventedFromAPageThatHasNone()
    {
        Assert.Null(WeChatMp.FollowersFromHome("<html><body>扫码登录</body></html>"));
    }

    [Fact]
    public void ANumberIsReadByTheNameOfItsFieldNotByItsPosition()
    {
        using var document = JsonDocument.Parse("""
            {"appmsg_list":[{"title":"一篇","link":"https://mp.weixin.qq.com/s/d","create_time":1700000000,
              "read_num":482,"like_num":12,"old_like_num":3,"comment_count":2}]}
            """);

        var article = WeChatMp.Published(null, document.RootElement).Single();

        Assert.Equal(482, article.Read);
        Assert.Equal(12, article.Like);
        Assert.Equal(3, article.Recommend);
        Assert.Equal(2, article.Comments);
    }

    [Fact]
    public void CountsNestedInAStringifiedStatObjectAreReadToo()
    {
        using var document = JsonDocument.Parse("""
            {"appmsg_list":[{"title":"两篇","link":"https://mp.weixin.qq.com/s/e","create_time":1700000000,
              "appmsg_stat":"{\"read_num\":\"99\",\"like_num\":4,\"comment_count\":1}"}]}
            """);

        var article = WeChatMp.Published(null, document.RootElement).Single();

        Assert.Equal(99, article.Read);
        Assert.Equal(4, article.Like);
        Assert.Equal(1, article.Comments);
    }

    [Fact]
    public void ThePublishRowAndTheMassSendRowOfOneArticleKeepTheNumbers()
    {
        // 发布 rows come first and usually have no counts; the 群发 row of the same title carries them.
        using var publish = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            publish_page = """
                {"publish_list":[{"publish_info":"{\"appmsgex\":[{\"title\":\"同一篇\",\"link\":\"https://mp.weixin.qq.com/s/f\",\"update_time\":1700000000}]}"}]}
                """,
        }));
        using var legacy = JsonDocument.Parse("""
            {"app_msg_list":[{"title":"同一篇","link":"https://mp.weixin.qq.com/s/f","create_time":1700000000,"read_num":77}]}
            """);

        var articles = WeChatMp.Published(publish.RootElement, legacy.RootElement);

        Assert.Single(articles);
        Assert.Equal(77, articles[0].Read);
    }

    [Fact]
    public void ArticleRowsAreReadFromTheContentAnalysisTable()
    {
        // The new table's answer: one row is a list of {key,value} pairs, deep under body.tables[].lines[].
        // read_user is people, not views, and read_subscribe_user is the follows a read brought in.
        using var document = JsonDocument.Parse("""
            {"base_resp":{"ret":0},"body":{"tables":[{"count":1,"lines":[{"fields":[
                {"key":"ref_date","value":"2026-11-27"},{"key":"msgid","value":"2247484064_1"},
                {"key":"read_user","value":"3244"},{"key":"share_user","value":"11"},
                {"key":"read_subscribe_user","value":"3"},{"key":"publish_type","value":"0"},
                {"key":"finish_read_rate","value":"0.441430"},{"key":"title","value":"不再免费，苹果开启收费模式"}]}]}]}}
            """);

        var rows = WeChatMp.AnalysisRows(document.RootElement);

        var row = Assert.Single(rows);
        Assert.Equal("不再免费，苹果开启收费模式", row.Title);
        Assert.Equal("2247484064_1", row.Msgid);
        // The new table answers people: read_user fills Read, share_user fills Sharers — Share (times) stays empty.
        Assert.Equal(3244, row.Read);
        Assert.Null(row.Share);
        Assert.Equal(11, row.Sharers);
        Assert.Equal(3, row.Gained);
        Assert.True(row.Refdate > 0);
    }

    [Fact]
    public void TheOlderContentAnalysisTableIsReadToo()
    {
        // The spelling datacubequery answers: flat rows, views instead of people, and the publication day compact.
        using var document = JsonDocument.Parse("""
            {"base_resp":{"err_msg":"ok","ret":0},"data":[
              {"appmsgid":"2247484064","itemidx":"1","msgid":"2247484064_1","refdate":"20261127",
               "total_pv":"3364","total_share":"29","total_read_finish":"3","send_succ":"19",
               "title":"不再免费，苹果开启收费模式"}]}
            """);

        var rows = WeChatMp.AnalysisRows(document.RootElement);

        var row = Assert.Single(rows);
        Assert.Equal("2247484064_1", row.Msgid);
        // The older table answers times: total_share fills Share, and it carries no people count.
        Assert.Equal(3364, row.Read);
        Assert.Equal(29, row.Share);
        Assert.Null(row.Sharers);
        Assert.Equal(3, row.Gained);
    }

    [Fact]
    public void TheDetailPageCarriesTheCountsTheListsDoNot()
    {
        // The detail page prints the article's full numbers in its markup, server-rendered; a title with a brace in
        // it must not end the object scan early. This is the block a personal account's console answers with.
        const string html = """
            <script>window.wx.cgiData = { articleData:
              {"title":"不再免费 {brace} 测试","msgid":"2247484064_1","publish_date":"20261127",
               "article_data_new":{"read_pv":3364,"avg_article_read_time":30,"finished_read_pv_ratio":0.436682522297,
                 "follow_after_read_uv":3,"share_pv":29,"zaikan_cnt":7,"like_cnt":7,"praise_money":0,
                 "comment_cnt":6,"interaction_ratio":0.0145659931004,"listen_pv":0,"avg_listen_duration":0},
               "article_jump_stat":[]}};
            </script>
            """;

        var stats = WeChatMp.DetailNumbers(html);

        Assert.NotNull(stats);
        Assert.Equal(3364, stats!.Read);
        Assert.Equal(7, stats.Like);
        Assert.Equal(7, stats.Wow);
        Assert.Equal(29, stats.Share);
        Assert.Equal(6, stats.Comments);
        Assert.Equal(3, stats.Follows);
        Assert.True(Math.Abs((stats.FinishRatio ?? 0) - 0.436682522297) < 1e-9);
        Assert.Equal(30, stats.AvgReadTime);
    }

    [Fact]
    public void UnreadCommentsComeFromTheCommentThreadsReadPosition()
    {
        // The real shape of misc/appmsgcomment?action=list_latest_comment: app_msg_list is a JSON string, each
        // article carries its comment thread with the author's read position (last_read_id) and, per comment, the
        // unread replies (new_reply.new_reply_total_cnt). The red dots on the bootstrap stay zero for all of this.
        var app = """
            {"app_msg":[
              {"id":1000,"item":{"title":"今天发的"},
               "comment":{"comment":[
                  {"id":1,"nick_name":"许自明","content":"鸿蒙牛批","reply":{"reply_count":2},
                   "new_reply":{"reply_list":[],"reply_total_cnt":2,"new_reply_total_cnt":2}},
                  {"id":2,"nick_name":"另一位","content":"第二条留言"}],
                "last_read_id":1,"last_read_time":1795916188,"total_count":2},
               "new_comment_cnt":0,"total_comment_cnt":2},
              {"id":2000,"item":{"title":"没有留言的"},"new_comment_cnt":0,"total_comment_cnt":0}]}
            """;
        using var document = JsonDocument.Parse(
            "{\"app_msg_list\":" + JsonSerializer.Serialize(app) + "}");

        var perArticle = new Dictionary<string, long>();
        var unread = WeChatMp.UnreadComments(document.RootElement, perArticle);

        // article 1000: one comment past the read position (id 2) plus two unread replies
        Assert.Equal(3, unread);
        Assert.Equal(3, perArticle["1000"]);
        Assert.False(perArticle.ContainsKey("2000"));
        Assert.Equal(0, WeChatMp.UnreadComments(JsonDocument.Parse("{}").RootElement));
        Assert.Equal(0, WeChatMp.UnreadComments(JsonDocument.Parse("""{"app_msg_list":"not json"}""").RootElement));
    }

    [Fact]
    public void AnArticleWhoseDataIsNotProducedYetAnswersNoCounts()
    {
        // One day's numbers are produced from the day after publication on: an article published today answers the
        // page's shell, which carries the words but not the block.
        const string shell = """
            <div>内容分析</div><div>本页面仅统计发表后30天内的数据</div>
            <div>第一次发布内容后，将从次日开始生产数据。</div>
            <script>window.wx.cgiData = { trendSource: '', articleData: {} };</script>
            """;

        Assert.Null(WeChatMp.DetailNumbers(shell));
    }

    [Fact]
    public void AnArticleAndAPicturePostSharingATitleStayTwoRows()
    {
        // The console's item_show_type marks the kind (0 article, 8 picture post); the same title can exist as
        // both, and they are two posts — the rows keep their own kind and the match never crosses kinds.
        using var publish = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            publish_page = """
                {"publish_list":[
                  {"publish_info":"{\"appmsgex\":[{\"title\":\"同一篇\",\"item_show_type\":\"8\",\"aid\":\"1000_1\",\"link\":\"https://mp.weixin.qq.com/s/a\",\"update_time\":1700000000}]}"},
                  {"publish_info":"{\"appmsgex\":[{\"title\":\"同一篇\",\"item_show_type\":\"0\",\"aid\":\"1000_2\",\"link\":\"https://mp.weixin.qq.com/s/b\",\"update_time\":1700000600}]}"}]}
                """,
        }));

        var articles = WeChatMp.Published(publish.RootElement, null);
        Assert.Equal(2, articles.Count);
        Assert.Equal([8, 0], articles.Select(a => a.ShowType));

        var rows = new List<WeChatMp.AnalysisRow>
        {
            new("同一篇", "1000_1", articles[0].At, 20, null, 1, 0, 8),
            new("同一篇", "1000_2", articles[1].At, 300, 5, null, 0, 0),
        };
        // A row without an aid still matches its own kind, never the twin's counts.
        Assert.Equal("1000_1", WeChatMp.MatchAnalysis(rows, new WeChatMp.RawArticle("同一篇", "", articles[0].At, 0, 0, 0, 0, "", 8))!.Msgid);
        Assert.Equal("1000_2", WeChatMp.MatchAnalysis(rows, new WeChatMp.RawArticle("同一篇", "", articles[1].At, 0, 0, 0, 0))!.Msgid);
        Assert.Equal("image", WeChatMp.KindOf(8));
        Assert.Equal("article", WeChatMp.KindOf(0));
    }

    [Fact]
    public void AnArticleIsMatchedToItsAnalysisRowByIdThenByDay()
    {
        var rows = new List<WeChatMp.AnalysisRow>
        {
            new("同一篇", "1000_1", DayMs(20), 1, null, null, 0),
            new("同一篇", "1000_2", DayMs(27), 2, null, null, 0),
            new("另一篇", "2000_1", DayMs(27), 5, null, null, 0),
        };

        // A title can repeat: the row whose publication day is the article's own keeps its counts.
        var byDay = WeChatMp.MatchAnalysis(rows, new WeChatMp.RawArticle("同一篇", "", DayMs(27), 0, 0, 0, 0));
        Assert.Equal("1000_2", byDay!.Msgid);
        // A row keyed by the article's own msgid beats a title match.
        var byId = WeChatMp.MatchAnalysis(rows, new WeChatMp.RawArticle("另一篇", "", DayMs(25), 0, 0, 0, 0, "1000_1"));
        Assert.Equal("1000_1", byId!.Msgid);
        Assert.Null(WeChatMp.MatchAnalysis(rows, new WeChatMp.RawArticle("没有的", "", DayMs(27), 0, 0, 0, 0)));
    }

    private static long DayMs(int day) =>
        new DateTimeOffset(2026, 11, day, 0, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, day)))
            .ToUnixTimeMilliseconds();
}
