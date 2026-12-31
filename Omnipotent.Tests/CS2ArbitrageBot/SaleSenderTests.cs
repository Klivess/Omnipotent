using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using System.Net;
using System.Text;
using System.Web;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;
using Bot = Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBot;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>
/// Steam and CSFloat as the bot sees them while it delivers a sale: one sale, one inventory item, offers that need a
/// confirmation signed with the right secret. Made-up ids throughout. Every request is kept in <see cref="Calls"/>.
/// </summary>
internal sealed class FakeTradeWorld : HttpMessageHandler
{
    public const string Secret = "AQIDBAUGBwgJCgsMDQ4PEBESExQ=";
    public const string Us = "76561197960287930", Buyer = "76561197960300000", Stranger = "76561197960399999";
    public const string Trade = "9001", Listing = "listing-1", Asset = "4455667788";
    public const string BuyerAccount = "34272", BuyerToken = "abCD_12-";

    public readonly List<string> Calls = new();
    public DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
    public DateTime SoldAt = new(2026, 12, 30, 11, 50, 0, DateTimeKind.Utc);

    // CSFloat
    public string TradeId = Trade, BuyerNow = Buyer, AccountNow = BuyerAccount;
    public string TradeState = "queued";
    public bool Accepted, CancelAsked, ListOmitsTradeLink;
    public string? LinkedOffer;
    public int LinkedState;
    private string TradeUrl => $"https://steamcommunity.com/tradeoffer/new/?partner={AccountNow}&token={BuyerToken}";
    public HttpStatusCode AcceptAnswer = HttpStatusCode.OK, ReportAnswer = HttpStatusCode.OK, CancelPingAnswer = HttpStatusCode.OK;
    public Action? OnAccept;

    // Steam
    public string SteamSecret = Secret;
    public bool SignedOut, OffersUnreadable, ConfirmationsUnreachable, CancelFails;
    /// <summary>An offer Steam lists but won't show by itself.</summary>
    public string? HiddenOffer;
    /// <summary>How many times Steam's list of sent offers comes back empty although there are some.</summary>
    public int BlankOfferLists;
    public int HoldSeconds, TheirHoldSeconds, ConfirmationLag;
    /// <summary>Steam's clock against this one's. Steam refuses what is signed for more than a minute away from its own time.</summary>
    public int SteamClockAhead;
    /// <summary>How many times Steam doesn't say what time it is.</summary>
    public int ClockFailures;
    /// <summary>Steam makes the confirmed offer, but its answer never arrives.</summary>
    public bool LoseConfirmAnswer;
    public Action? OnGetList;
    public string? SendRefusal;
    /// <summary>Steam makes the offer but its answer never arrives.</summary>
    public bool LoseSendAnswer;
    public readonly Dictionary<string, JObject> Offers = new();
    public readonly List<(string Id, string Nonce, string Creator, int Type)> Waiting = new() { ("501", "61", "777000", 3), ("502", "62", "888000", 2) };
    public readonly List<string> Confirmed = new();
    private readonly HashSet<string> usedTimes = new();
    private int nextOffer = 7000;

    public int Count(string part) => Calls.Count(c => c.Contains(part, StringComparison.Ordinal));
    public int State(string offer) => (int)Offers[offer]["trade_offer_state"]!;

    public JObject TradeJson(bool full = true) => new()
    {
        ["id"] = TradeId, ["state"] = TradeState, ["contract_id"] = Listing, ["seller_id"] = Us, ["buyer_id"] = BuyerNow,
        ["created_at"] = SoldAt.ToString("o"), ["accepted_at"] = Accepted ? SoldAt.AddMinutes(1).ToString("o") : null,
        ["wait_for_cancel_ping"] = CancelAsked,
        ["trade_url"] = full || !ListOmitsTradeLink ? TradeUrl : null,
        ["steam_offer"] = LinkedOffer == null ? null : new JObject { ["id"] = LinkedOffer, ["state"] = LinkedState, ["sent_at"] = SoldAt.ToString("o") },
        ["contract"] = new JObject { ["id"] = Listing, ["price"] = 294, ["state"] = "sold", ["item"] = new JObject { ["asset_id"] = Asset, ["market_hash_name"] = "Sticker | Example" } },
    };

    /// <summary>CSFloat cancelled the sale, put the listing back up, and someone else bought it. Returns the cancelled sale.</summary>
    public JObject SellAgainToSomeoneElse()
    {
        TradeState = "cancelled";
        var old = TradeJson();
        (TradeId, BuyerNow, AccountNow, TradeState, Accepted, LinkedOffer, LinkedState) = ("9002", Stranger, "134271", "queued", false, null, 0);
        SoldAt = Now = Now.AddMinutes(20);
        return old;
    }

    public string AddOffer(int state, string assetId = Asset, string partner = BuyerAccount, int received = 0)
    {
        string id = (++nextOffer).ToString();
        Offers[id] = new JObject
        {
            ["tradeofferid"] = id, ["accountid_other"] = long.Parse(partner), ["trade_offer_state"] = state, ["is_our_offer"] = true,
            ["items_to_give"] = new JArray(new JObject { ["appid"] = 730, ["contextid"] = "2", ["assetid"] = assetId }),
            ["items_to_receive"] = new JArray(Enumerable.Range(0, received).Select(i => new JObject { ["assetid"] = "1" + i })),
            ["time_created"] = 1798650000, ["time_updated"] = 1798650000,
        };
        if (state == 9) Waiting.Add(("9" + id, "5" + id, id, 2));
        return id;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
        var uri = request.RequestUri!;
        string path = uri.Host + uri.AbsolutePath;
        Calls.Add($"{request.Method} {path} {body}");
        var query = HttpUtility.ParseQueryString(uri.Query);
        return path switch
        {
            _ when path == "csfloat.com/api/v1/trades/" + TradeId => Json(TradeJson()),
            "csfloat.com/api/v1/trades/bulk/accept" => Accept(body),
            "csfloat.com/api/v1/trades/steam-status/new-offer" => Report(body, link: true),
            "csfloat.com/api/v1/trades/steam-status/offer" => Report(body, link: false),
            _ when path == "csfloat.com/api/v1/trades/" + TradeId + "/cancel-ping" => CancelPingAnswer != HttpStatusCode.OK ? Json(new JObject { ["message"] = "not now" }, status: CancelPingAnswer) : Json(new JObject(), () => TradeState = "cancelled"),
            "api.steampowered.com/ITwoFactorService/QueryTime/v1/" => ClockFailures > 0 && ClockFailures-- > 0 ? new(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") } : Json(new JObject { ["response"] = new JObject { ["server_time"] = SteamTime.ToString() } }),
            "api.steampowered.com/ITwoFactorService/QueryStatus/v1/" => Json(new JObject { ["response"] = new JObject { ["device_identifier"] = "android:registered" } }),
            "api.steampowered.com/IEconService/GetTradeOffers/v1/" => OffersUnreadable ? new(HttpStatusCode.ServiceUnavailable) : BlankOfferLists > 0 && BlankOfferLists-- > 0 ? Json(new JObject { ["response"] = new JObject() }) : Json(new JObject { ["response"] = new JObject { ["trade_offers_sent"] = new JArray(Offers.Values) } }),
            "api.steampowered.com/IEconService/GetTradeOffer/v1/" => query["tradeofferid"] != HiddenOffer && Offers.TryGetValue(query["tradeofferid"]!, out var one) ? Json(new JObject { ["response"] = new JObject { ["offer"] = one } }) : Json(new JObject { ["response"] = new JObject() }),
            "api.steampowered.com/IEconService/GetTradeHoldDurations/v1/" => Json(new JObject
            {
                ["response"] = new JObject
                {
                    ["my_escrow"] = new JObject { ["escrow_end_duration_seconds"] = HoldSeconds },
                    ["their_escrow"] = new JObject { ["escrow_end_duration_seconds"] = TheirHoldSeconds },
                    ["both_escrow"] = new JObject { ["escrow_end_duration_seconds"] = Math.Max(HoldSeconds, TheirHoldSeconds) },
                },
            }),
            "steamcommunity.com/tradeoffer/new/send" => Send(request, HttpUtility.ParseQueryString(body)),
            "steamcommunity.com/mobileconf/getlist" => GetList(query),
            "steamcommunity.com/mobileconf/ajaxop" => Allow(query),
            _ when path.StartsWith("steamcommunity.com/tradeoffer/") && path.EndsWith("/cancel") => Cancel(uri.Segments[2].TrimEnd('/')),
            _ => throw new InvalidOperationException("Unexpected request: " + path),
        };
    }

    private static HttpResponseMessage Json(JObject body, Action? then = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        then?.Invoke();
        return new(status) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };
    }

    private HttpResponseMessage Accept(string body)
    {
        if (AcceptAnswer != HttpStatusCode.OK) return Json(new JObject { ["message"] = "not allowed" }, status: AcceptAnswer);
        Assert.Equal(TradeId, (string)JObject.Parse(body)["trade_ids"]![0]!);
        (Accepted, TradeState) = (true, "pending");
        OnAccept?.Invoke();
        return Json(new JObject());
    }

    private HttpResponseMessage Report(string body, bool link)
    {
        if (ReportAnswer != HttpStatusCode.OK) return Json(new JObject { ["message"] = "busy" }, status: ReportAnswer);
        var json = JObject.Parse(body);
        if (link) { LinkedOffer = (string)json["offer_id"]!; return Json(new JObject()); }
        var offer = json["sent_offers"]![0]!;
        if ((string)offer["offer_id"]! == LinkedOffer) LinkedState = (int)offer["state"]!;
        return Json(new JObject());
    }

    private HttpResponseMessage Send(HttpRequestMessage request, System.Collections.Specialized.NameValueCollection form)
    {
        Assert.Contains("steamLoginSecure=", string.Join(";", request.Headers.GetValues("Cookie")));
        Assert.Contains("partner=" + AccountNow, string.Join("", request.Headers.GetValues("Referer")));
        Assert.Equal("session-1", form["sessionid"]);
        Assert.Equal(BuyerNow, form["partner"]);
        Assert.Equal(BuyerToken, (string)JObject.Parse(form["trade_offer_create_params"]!)["trade_offer_access_token"]!);
        var offer = JObject.Parse(form["json_tradeoffer"]!);
        Assert.Empty(offer["them"]!["assets"]!);
        var given = Assert.Single(offer["me"]!["assets"]!);
        Assert.Equal(Asset, (string)given["assetid"]!);
        Assert.Equal(1, (int)given["amount"]!);
        if (SendRefusal != null) return Json(new JObject { ["strError"] = SendRefusal }, status: HttpStatusCode.InternalServerError);
        string id = AddOffer(9, partner: AccountNow);
        if (LoseSendAnswer) { LoseSendAnswer = false; throw new HttpRequestException("connection reset"); }
        return Json(new JObject { ["tradeofferid"] = id, ["needs_mobile_confirmation"] = true });
    }

    private long SteamTime => Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), waitedUntil) + SteamClockAhead;
    private long waitedUntil;

    /// <summary>Time passes for Steam while the bot waits, though no test really waits.</summary>
    public void Wait(TimeSpan time) => waitedUntil = Math.Max(waitedUntil, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)time.TotalSeconds);

    private JObject? SignatureProblem(System.Collections.Specialized.NameValueCollection query)
    {
        if (SignedOut) return new JObject { ["success"] = false, ["needauth"] = true };
        long time = long.Parse(query["t"]!);
        string expected = SteamTradeDesk.Sign(Convert.FromBase64String(SteamSecret), time, "conf");
        if (query["k"] != expected || query["a"] != Us || query["p"] != "android:registered" || query["tag"] != "conf" || Math.Abs(time - SteamTime) > 60 || !usedTimes.Add(query["t"]!))
            return new JObject { ["success"] = false, ["message"] = "Oh nooooooes!", ["detail"] = "It looks like your Steam Guard Mobile Authenticator is providing incorrect Steam Guard codes." };
        return null;
    }

    private HttpResponseMessage GetList(System.Collections.Specialized.NameValueCollection query)
    {
        if (ConfirmationsUnreachable) throw new HttpRequestException("no route");
        OnGetList?.Invoke();
        if (SignatureProblem(query) is { } no) return Json(no);
        bool lagging = ConfirmationLag > 0 && Offers.Count > 0 && ConfirmationLag-- > 0;
        return Json(new JObject
        {
            ["success"] = true,
            ["conf"] = new JArray(Waiting.Where(w => !lagging || w.Id is "501" or "502")
                .Select(w => new JObject { ["type"] = w.Type, ["id"] = w.Id, ["creator_id"] = w.Creator, ["nonce"] = w.Nonce, ["type_name"] = "x" })),
        });
    }

    private HttpResponseMessage Allow(System.Collections.Specialized.NameValueCollection query)
    {
        if (SignatureProblem(query) is { } no) return Json(no);
        Assert.Equal("allow", query["op"]);
        var entry = Waiting.Single(w => w.Id == query["cid"] && w.Nonce == query["ck"]);
        Waiting.Remove(entry);
        Confirmed.Add(entry.Creator);
        if (Offers.TryGetValue(entry.Creator, out var offer)) offer["trade_offer_state"] = 2;
        if (LoseConfirmAnswer) throw new HttpRequestException("connection reset");
        return Json(new JObject { ["success"] = true });
    }

    private HttpResponseMessage Cancel(string offerId)
    {
        if (CancelFails) return new(HttpStatusCode.BadGateway) { Content = new StringContent("") };
        Offers[offerId]["trade_offer_state"] = 6;
        return Json(new JObject { ["tradeofferid"] = offerId });
    }
}

public class SaleSenderTests
{
    private readonly FakeTradeWorld world = new();
    private readonly List<string> log = new();
    private readonly List<string> saved = new();
    private string? secret = FakeTradeWorld.Secret;
    private readonly PurchasedListing position = new()
    {
        ItemMarketHashName = "Sticker | Example", CSFloatListingID = "bought-1", CSFloatResaleListingID = FakeTradeWorld.Listing, CSFloatResalePriceCents = 294,
        CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale, LastTradeState = "resale:queued",
    };

    /// <summary>Stands in for the vault (which has its own tests). A text that is no secret is one that can't be opened.</summary>
    private sealed class KeptInMemory(Func<string?> secret) : IConfirmationSigner
    {
        public string? KeptSecret => string.IsNullOrWhiteSpace(secret()) ? null : secret();
        public string Sign(long steamTime) => SteamTradeDesk.ReadIdentitySecret(secret()) is { } bytes
            ? SteamTradeDesk.Sign(bytes, steamTime, SteamTradeDesk.ConfirmationTag)
            : throw new SecretUnusableException("the saved identity secret can't be opened on this server", true);
    }

    private readonly List<TimeSpan> waits = new();
    private SteamTradeDesk? desk;
    private bool loginLapsed;

    private SaleSender Sender()
    {
        var http = new HttpClient(world, disposeHandler: false);
        Task NoWait(TimeSpan wait, CancellationToken __) { waits.Add(wait); world.Wait(wait); return Task.CompletedTask; }
        return new SaleSender(
            desk ??= new SteamTradeDesk(http, () => Task.FromResult<SteamWebSession?>(loginLapsed ? null : new("sessionid=session-1; steamLoginSecure=x", "session-1", FakeTradeWorld.Us, "access")), NoWait),
            new CSFloatWrapper(null, http), new KeptInMemory(() => secret), () => Task.FromResult<string?>(loginLapsed ? null : FakeTradeWorld.Us),
            p => { saved.Add($"{p.DeliveryTradeId}|{p.DeliveryOfferId}"); return Task.CompletedTask; },
            m => { log.Add(m); return Task.CompletedTask; }, () => world.Now, NoWait);
    }

    /// <summary>One trade poll, by a bot that has just started (nothing kept in memory but the saved position).</summary>
    private async Task<bool> PollAsync(bool maySend = true) => (await TurnAsync(maySend: maySend)).NeedsKlives;

    private Task<SaleSender.DeliveryTurn> TurnAsync(JObject? earlierSale = null, bool maySend = true)
    {
        var newest = world.TradeJson(full: false);
        return Sender().TakeTurnAsync(position, position.DeliveryTradeId == world.TradeId ? newest : earlierSale, newest, maySend, CancellationToken.None);
    }

    private void AssertNothingHappened()
    {
        Assert.Equal(0, world.Count("bulk/accept"));
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
        Assert.False(world.Accepted);
        Assert.Empty(world.Offers);
    }

    // ───────── The whole way ─────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the list of trades can leave the buyer's trade link out
    public async Task ASale_IsAcceptedSentConfirmedAndReported_InOnePoll(bool listOmitsTradeLink)
    {
        world.ListOmitsTradeLink = listOmitsTradeLink;
        Assert.False(await PollAsync());

        string offer = Assert.Single(world.Offers).Key;
        Assert.True(world.Accepted);
        Assert.Equal(2, world.State(offer));
        Assert.Equal((offer, 2), (world.LinkedOffer, world.LinkedState));
        Assert.Equal(offer, position.DeliveryOfferId);
        Assert.Equal(world.Now, position.DeliveryConfirmedUtc);
        Assert.Equal("", position.DeliveryProblem);
        Assert.Contains(FakeTradeWorld.Trade + "|", saved); // written down before the offer existed
    }

    [Fact]
    public async Task OnlyTheSalesOwnConfirmation_IsConfirmed()
    {
        await PollAsync();
        Assert.Equal(new[] { position.DeliveryOfferId }, world.Confirmed);
        Assert.Equal(new[] { "777000", "888000" }, world.Waiting.Select(w => w.Creator)); // a Market listing and another trade
    }

    [Fact]
    public async Task LaterPolls_SendNothingAgain_AndPassOnThatTheBuyerAccepted()
    {
        await PollAsync();
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        await PollAsync();
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
        Assert.Equal(1, world.Count("bulk/accept"));
        Assert.Equal(world.Now, position.DeliveryAcceptedUtc);
        Assert.Equal(3, world.LinkedState);

        // The sale stays open for the week CSFloat waits; the bot has nothing left to ask Steam meanwhile.
        int calls = world.Calls.Count;
        Assert.False(await PollAsync());
        Assert.Equal(calls, world.Calls.Count);
    }

    // ───────── No confirmation, no sending ─────────

    [Fact]
    public async Task WithTheWrongSecret_NothingIsAcceptedOrSent_AndKlivesHearsAtOnce()
    {
        world.SteamSecret = "FBMSERAPDg0MCwoJCAcGBQQDAgE=";
        Assert.True(await PollAsync());
        AssertNothingHappened();
        Assert.Contains("incorrect Steam Guard codes", position.DeliveryProblem);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("not a secret")]
    [InlineData("QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo=")] // base64, but not 20 bytes
    public async Task WithoutAUsableSecret_NothingIsAcceptedOrSent(string? text)
    {
        secret = text;
        Assert.True(await PollAsync());
        AssertNothingHappened();
        Assert.Equal(0, world.Count("mobileconf"));
    }

    [Theory]
    [InlineData("signed out")]
    [InlineData("confirmations unreachable")]
    [InlineData("offers unreadable")]
    public async Task WhenSteamCantBeAsked_NothingIsAcceptedOrSent_AndTheNextPollDoesIt(string trouble)
    {
        world.SignedOut = trouble == "signed out";
        world.ConfirmationsUnreachable = trouble == "confirmations unreachable";
        world.OffersUnreadable = trouble == "offers unreadable";
        Assert.False(await PollAsync()); // may pass by itself: no message yet
        AssertNothingHappened();
        Assert.NotEqual("", position.DeliveryProblem);

        world.SignedOut = world.ConfirmationsUnreachable = world.OffersUnreadable = false;
        Assert.False(await PollAsync());
        Assert.Equal(2, world.State(position.DeliveryOfferId));
        Assert.Equal("", position.DeliveryProblem);
    }

    [Theory]
    [InlineData(15 * 86400, 0, "15 days because of this account")]
    [InlineData(0, 3 * 86400, "3 days because of the buyer")]
    public async Task ATradeSteamWouldHold_IsNotStarted(int ours, int theirs, string expected)
    {
        (world.HoldSeconds, world.TheirHoldSeconds) = (ours, theirs);
        Assert.True(await PollAsync());
        AssertNothingHappened();
        Assert.Contains(expected, position.DeliveryProblem);
    }

    // ───────── Never twice ─────────

    [Fact]
    public async Task AnOfferWhoseAnswerWasLost_IsFoundAndConfirmed_NotSentAgain()
    {
        world.LoseSendAnswer = true;
        Assert.False(await PollAsync());
        Assert.Equal("", position.DeliveryOfferId);
        Assert.Equal(FakeTradeWorld.Trade, position.DeliveryTradeId);

        world.Now = world.Now.AddSeconds(90);
        await PollAsync();
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
        Assert.Equal(2, world.State(Assert.Single(world.Offers).Key));
    }

    [Fact]
    public async Task AnotherTryRightAfterAFailedOne_Waits()
    {
        world.SendRefusal = "There was an error sending your trade offer. Please try again later. (16)";
        Assert.False(await PollAsync()); // Steam says this now and then, and the next try works: no reason to call Klives yet
        Assert.Contains("(16)", position.DeliveryProblem);
        await PollAsync();
        Assert.Equal(1, world.Count("tradeoffer/new/send"));

        var asked = new List<bool>();
        for (int i = 0; i < 24; i++) { world.Now = world.Now.AddSeconds(90); asked.Add(await PollAsync()); }
        Assert.Equal(SaleSender.MaxAttempts, world.Count("tradeoffer/new/send"));
        Assert.Equal(23, asked.IndexOf(true)); // with the last try, 36 minutes on: ten bad minutes at Steam don't use them all up
        Assert.Contains("(16)", position.DeliveryProblem);
    }

    [Fact]
    public async Task AnOfferKlivesMadeByHand_IsConfirmedAndNotDoubled()
    {
        world.Accepted = true;
        string byHand = world.AddOffer(9);
        await PollAsync();
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
        Assert.Equal(new[] { byHand }, world.Confirmed);
    }

    [Theory]
    [InlineData("12345", 0)] // to someone else
    [InlineData(FakeTradeWorld.BuyerAccount, 1)] // a swap, not a sale
    public async Task AnItemInAnotherOffer_IsLeftAlone(string partner, int received)
    {
        world.AddOffer(9, partner: partner, received: received);
        Assert.True(await PollAsync());
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
        Assert.Equal(0, world.Count("bulk/accept"));
        Assert.Empty(world.Confirmed);
    }

    [Fact]
    public async Task AConfirmationThatTakesAMoment_IsWaitedFor()
    {
        world.ConfirmationLag = 3; // the proof after sending, and the first two looks
        Assert.False(await PollAsync());
        Assert.Equal(2, world.State(position.DeliveryOfferId));
    }

    [Fact]
    public async Task AnOfferThatCouldNotBeConfirmed_IsConfirmedByALaterPoll()
    {
        world.ConfirmationLag = 50;
        Assert.False(await PollAsync());
        Assert.Contains("made but not confirmed", position.DeliveryProblem);
        Assert.Equal(default, position.DeliveryConfirmedUtc);

        world.ConfirmationLag = 0;
        await PollAsync();
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
        Assert.Equal(2, world.State(position.DeliveryOfferId));
    }

    // ───────── The right item, to the right person, in time ─────────

    [Theory]
    [InlineData("contract_id", "someone-elses-listing")]
    [InlineData("seller_id", FakeTradeWorld.Stranger)]
    [InlineData("buyer_id", FakeTradeWorld.Stranger)] // the trade link is then not the buyer's
    [InlineData("buyer_id", FakeTradeWorld.Us)]
    [InlineData("trade_url", "https://steamcommunity.com.example.org/tradeoffer/new/?partner=34272&token=abCD_12-")]
    [InlineData("trade_url", "https://steamcommunity.com/tradeoffer/new/?partner=34272")]
    public void ASaleThatDoesntAddUp_IsRefused(string field, string value)
    {
        var trade = world.TradeJson();
        trade[field] = value;
        if (field == "contract_id") trade["contract"]!["id"] = value;
        var (sale, problem) = SaleSender.ReadSale(position, trade, FakeTradeWorld.Us);
        Assert.Null(sale);
        Assert.NotNull(problem);
    }

    [Fact]
    public void ASaleOfAnotherItem_IsRefused()
    {
        var trade = world.TradeJson();
        trade["contract"]!["item"]!["market_hash_name"] = "Karambit | Example";
        Assert.Null(SaleSender.ReadSale(position, trade, FakeTradeWorld.Us).Sale);
    }

    [Fact]
    public async Task ASaleCancelledWhileItWasBeingAccepted_IsNotSent()
    {
        world.OnAccept = () => world.TradeState = "cancelled";
        await PollAsync();
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
    }

    [Fact]
    public async Task CloseToTheDeadline_NothingNewIsSent()
    {
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(4);
        Assert.True(await PollAsync());
        AssertNothingHappened();
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Forbidden, false)] // not about the key: the protection in front of CSFloat, which passes
    [InlineData(HttpStatusCode.BadGateway, false)] // CSFloat's own trouble: tried again first
    public async Task WhenCSFloatRefusesTheAcceptance_NothingIsSent_AndKlivesHears(HttpStatusCode answer, bool atOnce)
    {
        world.AcceptAnswer = answer;
        Assert.Equal(atOnce, await PollAsync());
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
        Assert.Contains("not allowed", position.DeliveryProblem);
    }

    [Fact]
    public async Task WhenCSFloatCantBeTold_TheOfferStands_AndItIsToldLater()
    {
        world.ReportAnswer = HttpStatusCode.BadGateway;
        Assert.False(await PollAsync());
        Assert.Equal(2, world.State(position.DeliveryOfferId));
        Assert.Contains("couldn't be told", position.DeliveryProblem);
        world.ReportAnswer = HttpStatusCode.OK;
        await PollAsync();
        Assert.Equal((position.DeliveryOfferId, 2), (world.LinkedOffer, world.LinkedState));
        Assert.Equal("", position.DeliveryProblem);
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
    }

    [Fact]
    public async Task AnOfferTheBuyerTurnedDown_IsNotSentAgain()
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 7;
        world.Now = world.Now.AddMinutes(5);
        Assert.True(await PollAsync());
        Assert.Contains("turned", position.DeliveryProblem);
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
    }

    // ───────── A sale that falls through ─────────

    [Fact]
    public async Task WhenTheBuyerAsksToCancel_TheOfferIsTakenBack_BeforeTheBotAgrees()
    {
        await PollAsync();
        string offer = position.DeliveryOfferId;
        world.CancelAsked = true;
        Assert.False(await PollAsync());
        Assert.Equal(6, world.State(offer));
        Assert.True(world.Calls.FindIndex(c => c.Contains($"/{offer}/cancel")) < world.Calls.FindIndex(c => c.Contains("cancel-ping")));
        Assert.Equal("", position.DeliveryTradeId);
    }

    [Fact]
    public async Task WhenTheBuyerAskedToCancelFirst_NothingIsSent()
    {
        world.CancelAsked = true;
        await PollAsync();
        AssertNothingHappened();
        Assert.Equal(1, world.Count("cancel-ping"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the bot never learnt the offer's id
    public async Task TheOfferOfACancelledSale_IsTakenBack(bool answerWasLost)
    {
        world.LoseSendAnswer = answerWasLost;
        await PollAsync();
        string offer = Assert.Single(world.Offers).Key;
        world.TradeState = "cancelled";
        Assert.False(await PollAsync(maySend: false)); // also with sending switched off
        Assert.Equal(6, world.State(offer));
        Assert.False(SaleSender.HasOpenDelivery(position));
    }

    [Fact]
    public async Task WhileTheOldOfferCantBeChecked_TheItemIsNotSoldAgain()
    {
        await PollAsync();
        string offer = position.DeliveryOfferId;
        position.CurrentStrategicStage = StrategicStages.JustRetrieved; // CSFloat dropped the listing with the sale
        var gone = world.Offers[offer];
        world.Offers.Remove(offer);
        position.CSFloatResaleListingID = "";
        await Sender().TakeTurnAsync(position, null, null, true, CancellationToken.None);
        Assert.True(SaleSender.HasOpenDelivery(position));
        Assert.Contains(FakeTradeWorld.Asset, SaleSender.UnitsInOpenOffers(new[] { position }));
        Assert.Contains("can still accept it without paying", Assert.Single(Bot.DeliveryAlerts(position, new(null, false, OfLostSale: true), world.Now)).Message);

        world.Offers[offer] = gone;
        await Sender().TakeTurnAsync(position, null, null, true, CancellationToken.None);
        Assert.False(SaleSender.HasOpenDelivery(position));
        Assert.Empty(SaleSender.UnitsInOpenOffers(new[] { position }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelledSaleWhoseBuyerHasTheItem_IsReported_NotForgotten(bool seenAccepted)
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        if (seenAccepted) await PollAsync(); // the bot knew before CSFloat cancelled
        world.TradeState = "cancelled";
        var turn = await TurnAsync();
        Assert.True(turn.NeedsKlives);
        Assert.Contains("has the item", position.DeliveryProblem);
        Assert.Contains("CSFloat's support", Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now)).Message);
        Assert.False(SaleSender.HasOpenDelivery(position));
    }

    [Fact]
    public async Task WhenTheOldOfferCantBeTakenBack_TheNextSaleWaits_AndKlivesHearsAboutBoth()
    {
        await PollAsync();
        string old = position.DeliveryOfferId;
        var cancelled = world.SellAgainToSomeoneElse();
        position.ResaleSoldAtUtc = world.SoldAt;
        world.CancelFails = true;
        var turn = await TurnAsync(cancelled);
        Assert.Equal("9002", turn.OpenSaleId);
        Assert.Equal(1, world.Count("tradeoffer/new/send")); // only the first sale's
        // At once: the old buyer can take the item for nothing. The new sale: once it has waited half an hour.
        Assert.Equal("withdraw-offer:9001", Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now)).Key);
        var later = Bot.DeliveryAlerts(position, turn, world.Now.AddMinutes(31));
        Assert.Equal(new[] { "withdraw-offer:9001", "deliver:9002:send" }, later.Select(a => a.Key));
        Assert.Contains("Cancel the last buyer's trade offer", later[1].Message);

        world.CancelFails = false; // even if the old sale has dropped off the list by now
        turn = await TurnAsync(null);
        Assert.Equal(6, world.State(old));
        Assert.Empty(Bot.DeliveryAlerts(position, turn, world.Now.AddMinutes(40)));
        Assert.Equal(1, world.Count("tradeoffer/new/send")); // Steam's list may show the old offer a moment longer
        Assert.False((await TurnAsync(null)).NeedsKlives);
        Assert.NotEqual(old, position.DeliveryOfferId);
        Assert.Equal(2, world.State(position.DeliveryOfferId));
        Assert.Equal("9002", position.DeliveryTradeId);
    }

    [Fact]
    public async Task AnItemThatCameBackAfterADelivery_IsSentToItsNextBuyer()
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        await PollAsync();
        var failed = world.SellAgainToSomeoneElse();
        world.Offers.Clear(); // a reversed trade; Steam gave the unit a new id
        Assert.False((await TurnAsync(failed)).NeedsKlives);
        Assert.Equal("9002", position.DeliveryTradeId);
        Assert.Equal(default, position.DeliveryAcceptedUtc);
        Assert.Equal(2, world.State(position.DeliveryOfferId));
    }

    [Fact]
    public async Task WhatWentWrongWithACancelledSale_IsNotHeldAgainstTheNext()
    {
        world.SignedOut = true;
        await PollAsync();
        Assert.NotEqual("", position.DeliveryProblem);
        world.TradeState = "cancelled";
        await PollAsync();
        Assert.Equal("", position.DeliveryProblem);
    }

    // ───────── An offer Klives sent by hand after the bot's was turned down ─────────

    /// <summary>The buyer turned the bot's offer down, and Klives sent another from CSFloat's page. Returns both.</summary>
    private async Task<(string Bots, string ByHand)> SendAnotherByHandAsync(int state = 2)
    {
        await PollAsync();
        string bots = position.DeliveryOfferId;
        world.Offers[bots]["trade_offer_state"] = 7;
        Assert.True(await PollAsync());
        string byHand = world.AddOffer(state);
        (world.LinkedOffer, world.LinkedState) = (byHand, state);
        return (bots, byHand);
    }

    [Fact]
    public async Task AnOfferSentByHandAfterwards_IsTheOneTheBotFollows()
    {
        var (_, byHand) = await SendAnotherByHandAsync();
        int reports = world.Count("steam-status");
        Assert.False(await PollAsync());
        Assert.Equal(byHand, position.DeliveryOfferId);
        Assert.Equal("", position.DeliveryProblem);
        Assert.Equal((byHand, 2), (world.LinkedOffer, world.LinkedState)); // CSFloat isn't sent back to the dead one
        Assert.Equal(reports, world.Count("steam-status"));

        world.Offers[byHand]["trade_offer_state"] = 3;
        await PollAsync();
        Assert.Equal((byHand, 3), (world.LinkedOffer, world.LinkedState));
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
    }

    [Fact]
    public async Task WhileSteamsListLags_ADeadOfferIsNotReportedOverTheOneCSFloatFollows()
    {
        var (bots, byHand) = await SendAnotherByHandAsync(state: 1); // neither open nor accepted as far as Steam says
        int reports = world.Count("steam-status");
        await PollAsync();
        Assert.Equal(bots, position.DeliveryOfferId);
        Assert.Equal(byHand, world.LinkedOffer);
        Assert.Equal(reports, world.Count("steam-status"));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task WhenTheBuyerAsksToCancel_AnOfferSentByHandCounts(int state, bool hasTheItem)
    {
        var (_, byHand) = await SendAnotherByHandAsync(state);
        world.CancelAsked = true;
        Assert.Equal(hasTheItem, await PollAsync());
        Assert.Equal(hasTheItem ? 0 : 1, world.Count("cancel-ping")); // agreeing pays the buyer back
        Assert.Equal(hasTheItem ? 3 : 6, world.State(byHand));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public async Task WhenTheSaleIsCancelled_AnOfferSentByHandCounts(int state, bool hasTheItem)
    {
        var (_, byHand) = await SendAnotherByHandAsync(state);
        world.TradeState = "cancelled";
        var turn = await TurnAsync();
        Assert.Equal(hasTheItem ? 3 : 6, world.State(byHand));
        Assert.Equal(hasTheItem, turn.NeedsKlives);
        Assert.Equal(hasTheItem, SaleSender.BuyerTookTheUnit(position));
        if (hasTheItem) Assert.EndsWith(":taken", Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now)).Key);
        else Assert.Equal("", position.DeliveryTradeId);
    }

    [Fact]
    public async Task WithTwoOffersOut_ACancelledSaleTakesBothBack()
    {
        await MakeAnUnconfirmedOfferAsync();
        string byHand = world.AddOffer(2);
        world.TradeState = "cancelled";
        await PollAsync();
        Assert.Equal(6, world.State(byHand));
        Assert.All(world.Offers.Keys, id => Assert.Equal(6, world.State(id)));
    }

    [Fact]
    public async Task ThatTheBuyerHasTheItem_IsHeard_AfterTheMessageThatTheOfferIsStillOpen()
    {
        await PollAsync();
        world.TradeState = "cancelled";
        world.CancelFails = true; // because the buyer is accepting it at this moment
        var open = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now));
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        var taken = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now));
        Assert.NotEqual(open.Key, taken.Key);
        Assert.Contains("the buyer has the item", taken.Title);
    }

    [Fact]
    public async Task WhenTheSameBuyerBuysAgain_TheOfferKlivesMadeForIt_IsKept()
    {
        await PollAsync();
        string first = position.DeliveryOfferId;
        world.TradeState = "cancelled";
        var cancelled = world.TradeJson();
        world.OffersUnreadable = true; // the bot can't reach Steam for a while
        world.CancelFails = true;
        await TurnAsync(cancelled);
        Assert.True(SaleSender.HasOpenDelivery(position));

        world.Offers[first]["trade_offer_state"] = 6; // Klives cancelled it, as they were asked to
        (world.TradeId, world.TradeState, world.Accepted) = ("9002", "queued", true);
        world.SoldAt = world.Now = world.Now.AddMinutes(20);
        string byHand = world.AddOffer(2);
        (world.LinkedOffer, world.LinkedState) = (byHand, 2);
        world.OffersUnreadable = world.CancelFails = false;
        Assert.False((await TurnAsync(cancelled)).NeedsKlives);
        Assert.Equal(2, world.State(byHand));
        Assert.Equal(("9002", byHand), (position.DeliveryTradeId, position.DeliveryOfferId));
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
    }

    [Fact]
    public async Task ANewSaleThatDoesntNameItsItem_IsNotTakenForTheSameDelivery()
    {
        await PollAsync();
        string first = position.DeliveryOfferId;
        world.TradeState = "cancelled";
        var cancelled = world.TradeJson();
        (world.TradeId, world.TradeState, world.Accepted, world.LinkedOffer) = ("9002", "queued", false, null);
        var bare = world.TradeJson(full: false);
        bare["contract"] = null;
        await Sender().TakeTurnAsync(position, cancelled, bare, true, CancellationToken.None);
        Assert.Equal(6, world.State(first));
    }

    [Fact]
    public async Task AnOfferThatCantBeReadByItself_IsJudgedByTheList()
    {
        await PollAsync();
        string offer = position.DeliveryOfferId;
        world.HiddenOffer = offer;
        world.TradeState = "cancelled";
        await PollAsync();
        Assert.Equal(6, world.State(offer));
        Assert.Equal("", position.DeliveryTradeId);
    }

    [Fact]
    public async Task AnOfferSteamNeverShowsAgain_HoldsTheItemForADay_NotForGood()
    {
        await PollAsync();
        world.Offers.Clear();
        world.TradeState = "cancelled";
        await PollAsync();
        Assert.True(SaleSender.HasOpenDelivery(position));
        world.Now += SaleSender.GoneAfter - TimeSpan.FromMinutes(1);
        await PollAsync();
        Assert.True(SaleSender.HasOpenDelivery(position));
        world.Now += TimeSpan.FromMinutes(1);
        await PollAsync();
        Assert.False(SaleSender.HasOpenDelivery(position));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnItemInABiggerDealWithTheSameBuyer_IsForKlivesToJudge(bool buyerAsked)
    {
        var (_, bigger) = await SendAnotherByHandAsync();
        ((JArray)world.Offers[bigger]["items_to_give"]!).Add(new JObject { ["assetid"] = "999" });
        if (buyerAsked) world.CancelAsked = true;
        else world.TradeState = "cancelled";
        var turn = await TurnAsync();
        Assert.True(turn.NeedsKlives);
        Assert.Contains("together with something else", position.DeliveryProblem);
        Assert.Equal(2, world.State(bigger));
        Assert.Equal(0, world.Count("cancel-ping"));
        Assert.True(SaleSender.HasOpenDelivery(position));
        if (!buyerAsked) Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now));
    }

    [Fact]
    public async Task ASecondRefusal_IsHeardToo()
    {
        await PollAsync();
        position.ResaleSoldAtUtc = world.SoldAt;
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 7;
        var first = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now));
        string byHand = world.AddOffer(2);
        (world.LinkedOffer, world.LinkedState) = (byHand, 2);
        await PollAsync();
        world.Offers[byHand]["trade_offer_state"] = 7;
        var second = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now));
        Assert.NotEqual(first.Key, second.Key);
        Assert.Equal("deliver", Bot.PublicAlertKey(second.Key)); // no trade or offer id on a page
        Assert.Equal("relist-overdue:buy-1", Bot.PublicAlertKey("relist-overdue:buy-1"));
    }

    // ───────── A sale that went through ─────────

    [Fact]
    public async Task ASaleThatWentThrough_IsNotAnnouncedAsCancelled()
    {
        var (_, byHand) = await SendAnotherByHandAsync();
        world.Offers[byHand]["trade_offer_state"] = 3;
        world.TradeState = "verified"; // between two checks
        position.CurrentStrategicStage = StrategicStages.StrategyCompleted;
        var turn = await TurnAsync();
        Assert.Empty(Bot.DeliveryAlerts(position, turn, world.Now.AddHours(3)));
        Assert.Equal("", position.DeliveryProblem);
    }

    [Fact]
    public async Task AFailedReportOfTheAcceptance_IsRepeatedSoon_AndForgottenOnceCSFloatKnows()
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        world.ReportAnswer = HttpStatusCode.ServiceUnavailable;
        await PollAsync();
        Assert.Contains("couldn't be told", position.DeliveryProblem);
        int reports = world.Count("steam-status");
        await PollAsync();
        Assert.Equal(reports + 1, world.Count("steam-status")); // not an hour after the last report that did arrive

        world.LinkedState = 3; // CSFloat found out by itself
        await PollAsync();
        Assert.Equal("", position.DeliveryProblem);
    }

    [Fact]
    public void AfterTheBuyerTookTheUnit_AnotherOneOfTheSameItemIsNotSoldInItsPlace()
    {
        var kept = new CSFloatWrapper.InventoryItem { AssetId = "2", MarketHashName = "Sticker | Example", Tradable = true };
        Assert.Equal("2", Bot.UnitToList(position, new[] { kept })!.AssetId);
        (position.DeliveryTradeId, position.DeliveryAcceptedUtc) = ("9001", world.Now);
        Assert.Throws<UnitNotInInventoryException>(() => Bot.UnitToList(position, new[] { kept }));
    }

    [Fact]
    public async Task AnOpenOfferSteamShowsWithoutItsItems_StopsTheSending()
    {
        string blank = world.AddOffer(2);
        world.Offers[blank].Remove("items_to_give");
        Assert.False(await PollAsync());
        AssertNothingSent();
        Assert.Contains("couldn't be read completely", position.DeliveryProblem);
    }

    private void AssertNothingSent()
    {
        Assert.Equal(0, world.Count("bulk/accept"));
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
    }

    // ───────── An offer that waited for its confirmation ─────────

    private async Task MakeAnUnconfirmedOfferAsync()
    {
        world.ConfirmationLag = 50;
        await PollAsync();
        world.ConfirmationLag = 0;
        Assert.Equal(9, world.State(position.DeliveryOfferId));
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    public async Task ASaleCancelledSinceTheListWasRead_IsNotConfirmed(string state)
    {
        await MakeAnUnconfirmedOfferAsync();
        var list = world.TradeJson(full: false); // still says the sale is open
        world.TradeState = state;
        await Sender().TakeTurnAsync(position, list, list, true, CancellationToken.None);
        Assert.Empty(world.Confirmed);
        Assert.Equal(9, world.State(position.DeliveryOfferId)); // the buyer can't accept it, and the next check takes it back
        Assert.False(await PollAsync());
        Assert.Equal(6, world.State(Assert.Single(world.Offers).Key));
    }

    [Fact]
    public async Task CloseToTheDeadline_AnOldOfferIsTakenBack_NotConfirmed()
    {
        await MakeAnUnconfirmedOfferAsync();
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(2);
        Assert.True(await PollAsync());
        Assert.Empty(world.Confirmed);
        Assert.Equal(6, world.State(position.DeliveryOfferId));
        Assert.Contains("took it back", position.DeliveryProblem);
    }

    [Fact]
    public async Task CloseToTheDeadline_AnOfferKlivesMade_IsLeftToThem()
    {
        world.Accepted = true;
        string byHand = world.AddOffer(9);
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(2);
        Assert.True(await PollAsync());
        Assert.Empty(world.Confirmed);
        Assert.Equal(9, world.State(byHand));
    }

    [Theory]
    [InlineData(false)] // Steam turned the bot's own attempt down, and Klives made this one
    [InlineData(true)] // or it could be the bot's: the answer to its attempt was lost
    public async Task CloseToTheDeadline_AnOfferTheBotOnlyFound_IsLeftToKlives(bool answerWasLost)
    {
        if (answerWasLost) world.LoseSendAnswer = true;
        else world.SendRefusal = "There was an error sending your trade offer. Please try again later. (16)";
        await PollAsync();
        Assert.Equal(1, position.DeliveryAttempts);
        string found = answerWasLost ? Assert.Single(world.Offers).Key : world.AddOffer(9);
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(2);
        Assert.True(await PollAsync());
        Assert.Equal(9, world.State(found));
        Assert.DoesNotContain("took it back", position.DeliveryProblem);
        Assert.Empty(world.Confirmed);
    }

    // ───────── Switched off ─────────

    [Fact]
    public async Task SwitchedOff_NothingIsSent()
    {
        Assert.False(await PollAsync(maySend: false));
        AssertNothingHappened();
        Assert.Equal("", position.DeliveryProblem);
    }

    [Fact]
    public async Task SwitchedOffMidway_TheOfferIsStillFollowed()
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        await PollAsync(maySend: false);
        Assert.Equal(world.Now, position.DeliveryAcceptedUtc);
        Assert.Equal(3, world.LinkedState); // CSFloat is told, so it doesn't cancel a sale whose item has gone
    }

    [Fact]
    public async Task SwitchedOffBeforeTheConfirmation_NothingIsConfirmed_AndKlivesHears()
    {
        await MakeAnUnconfirmedOfferAsync();
        Assert.True(await PollAsync(maySend: false));
        Assert.Empty(world.Confirmed);
        Assert.Contains("switched off", position.DeliveryProblem);
    }

    // ───────── Steam's list of offers can't always be believed ─────────

    [Fact]
    public async Task AnEmptyListAfterALostAnswer_IsNotTakenForNoOffer()
    {
        world.LoseSendAnswer = true;
        await PollAsync();
        world.Now = world.Now.AddMinutes(2);
        world.BlankOfferLists = 1;
        await PollAsync();
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
        Assert.Equal(2, world.State(Assert.Single(world.Offers).Key));
    }

    [Theory]
    [InlineData(2, 0)] // may still be open: nothing is sent past it
    [InlineData(null, 0)]
    [InlineData(6, 1)] // long over: no reason to stop
    public async Task AnUnreadableOffer_StopsTheSending_OnlyIfItMayBeOpen(int? state, int sent)
    {
        string odd = world.AddOffer(state ?? 0, assetId: "1");
        world.Offers[odd].Remove("accountid_other");
        if (state == null) world.Offers[odd].Remove("trade_offer_state");
        await PollAsync();
        Assert.Equal(sent, world.Count("tradeoffer/new/send"));
        Assert.Equal(sent == 0, position.DeliveryProblem.Contains("couldn't be read completely"));
    }

    [Fact]
    public void ASaleThatIsOnlyMissingFromTheList_KeepsItsOffer()
    {
        position.DeliveryTradeId = FakeTradeWorld.Trade;
        Assert.False(SaleSender.MustWithdraw(position, null));
        Assert.False(SaleSender.MustWithdraw(position, world.TradeJson()));
    }

    // ───────── What the page and Klives are told ─────────

    [Fact]
    public async Task TheStatus_SaysWhetherTheBotCanConfirm_AndIsNotCheckedAllTheTime()
    {
        var sender = Sender();
        await sender.RefreshStatusAsync(false, CancellationToken.None);
        Assert.Equal(SaleSendingState.Off, sender.Status.State);
        secret = null;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.NeedsSecret, sender.Status.State);

        secret = FakeTradeWorld.Secret;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.Ready, sender.Status.State);
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(1, world.Count("mobileconf/getlist"));

        world.SteamSecret = "FBMSERAPDg0MCwoJCAcGBQQDAgE="; // the authenticator was moved
        world.Now += SaleSender.ReadyRecheck;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.Problem, sender.Status.State);
        DateTime since = sender.Status.SinceUtc!.Value;
        world.Now += SaleSender.ProblemRecheck;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(since, sender.Status.SinceUtc);

        secret = world.SteamSecret; // a new secret is tried at once
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.Ready, sender.Status.State);
        Assert.Equal(0, world.Count("mobileconf/ajaxop")); // checking never confirms anything
    }

    [Fact]
    public void ADeliveryAlert_ComesAtOnceWhenKlivesIsNeeded_AndLaterWhenItMightStillWork()
    {
        position.ResaleSoldAtUtc = world.SoldAt;
        Assert.Empty(Bot.DeliveryAlerts(position, new("9001", true), world.SoldAt.AddMinutes(1)));
        position.DeliveryProblem = "Steam didn't answer";
        Assert.Empty(Bot.DeliveryAlerts(position, new("9001", false), world.SoldAt.AddMinutes(29)));
        var late = Assert.Single(Bot.DeliveryAlerts(position, new("9001", false), world.SoldAt.AddMinutes(30)));
        var atOnce = Assert.Single(Bot.DeliveryAlerts(position, new("9001", true), world.SoldAt.AddMinutes(2)));
        Assert.Contains("90 minutes are left", late.Message);
        Assert.Contains("keeps trying", late.Message);
        Assert.DoesNotContain("keeps trying", atOnce.Message);
        Assert.Contains("send it from the Trades page", atOnce.Message);
        Assert.Equal(late.Key, atOnce.Key); // one message per sale for the same kind of trouble

        // Sent after all, and then the buyer turns it down: a different kind, so the first message doesn't silence it.
        (position.DeliveryTradeId, position.DeliveryConfirmedUtc, position.DeliveryHelp) = ("9001", world.Now, DeliveryHelp.SendAgain);
        var declined = Assert.Single(Bot.DeliveryAlerts(position, new("9001", true), world.SoldAt.AddMinutes(50)));
        Assert.NotEqual(late.Key, declined.Key);
        Assert.Contains("won't send another", declined.Message);
    }

    [Fact]
    public void ATurnThatWasCutShort_IsHeardOf_WhenItKeepsHappening()
    {
        position.ResaleSoldAtUtc = world.SoldAt;
        var turn = SaleSender.Interrupted(position, null, world.TradeJson(), "Steam or CSFloat took too long to answer");
        Assert.Empty(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(5)));
        Assert.Contains("took too long", Assert.Single(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(31))).Message);
    }

    [Fact]
    public void AnAlertDiscordDidntTake_IsOfferedAgain()
    {
        var ledger = new AlertLedger(null);
        Assert.True(ledger.TryTake("deliver:9001:send", TimeSpan.FromDays(31), world.Now));
        Assert.False(ledger.TryTake("deliver:9001:send", TimeSpan.FromDays(31), world.Now));
        ledger.Release("deliver:9001:send");
        Assert.True(ledger.TryTake("deliver:9001:send", TimeSpan.FromDays(31), world.Now));
    }

    [Fact]
    public void ANewBuyerOfTheSameListing_GetsTheirOwnTwoHours()
    {
        position.ResaleTradeId = "";
        TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now, 0.75);
        Assert.Equal(world.SoldAt, position.ResaleSoldAtUtc);
        world.SellAgainToSomeoneElse(); // both between two polls: the cancelled state was never seen
        Assert.Equal(TradeTransition.ResaleSold, TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now, 0.75));
        Assert.Equal(world.SoldAt, position.ResaleSoldAtUtc);
        Assert.Equal(TradeTransition.None, TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now.AddMinutes(2), 0.75));
    }

    [Fact]
    public void AUnitInAnOpenOffer_IsNotListedForAnotherPosition()
    {
        var other = new PurchasedListing { ItemMarketHashName = "Sticker | Example", CSFloatListingID = "bought-2" };
        CSFloatWrapper.InventoryItem Unit(string asset) => new() { AssetId = asset, MarketHashName = "Sticker | Example", Tradable = true };
        (position.DeliveryTradeId, position.DeliveryAssetId) = ("9001", FakeTradeWorld.Asset);
        var taken = SaleSender.UnitsInOpenOffers(new[] { position, other });
        Assert.Equal("2", Bot.UnitToList(other, new[] { Unit(FakeTradeWorld.Asset), Unit("2") }, taken)!.AssetId);
        Assert.Null(Bot.UnitToList(other, new[] { Unit(FakeTradeWorld.Asset) }, taken));
        position.DeliveryAcceptedUtc = world.Now;
        Assert.Empty(SaleSender.UnitsInOpenOffers(new[] { position, other }));
    }

    [Fact]
    public void AnUnconfirmedOffer_StillGetsTheReminderBeforeTheDeadline()
    {
        position.ResaleSoldAtUtc = world.SoldAt;
        (position.DeliveryTradeId, position.DeliveryOfferId) = ("9001", "7001");
        (world.LinkedOffer, world.LinkedState) = ("7001", 9);
        DateTime late = world.SoldAt.AddMinutes(90);
        var first = Bot.WaitingTradeReminder(position, world.TradeJson(), late);
        Assert.Contains("Confirm it", first!.Value.Message);
        position.DeliveryConfirmedUtc = world.Now;
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), late));

        // The same listing sold again: what happened to the first sale doesn't silence the reminder for the second.
        world.SellAgainToSomeoneElse();
        position.ResaleSoldAtUtc = world.SoldAt;
        var second = Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90));
        Assert.Contains("has not been sent", second!.Value.Message);
        Assert.NotEqual(first.Value.Key, second.Value.Key);
    }

    // ───────── What the reviews of 30 December 2026 found ─────────

    [Fact]
    public async Task ASaleWhoseBuyerAlreadyHasTheOffer_IsAcceptedOnCSFloat()
    {
        string byHand = world.AddOffer(2); // Klives was quicker, straight on Steam
        Assert.False(await PollAsync());
        Assert.True(world.Accepted); // otherwise CSFloat cancels it, and the buyer has the item and the money
        Assert.Equal(byHand, position.DeliveryOfferId);
        Assert.Equal(0, world.Count("tradeoffer/new/send"));
        Assert.Equal((byHand, 2), (world.LinkedOffer, world.LinkedState));
        await PollAsync();
        Assert.Equal(1, world.Count("bulk/accept"));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.BadGateway, false)]
    public async Task WhenThatSaleCantBeAccepted_KlivesIsAskedToAcceptIt_NotToSendIt(HttpStatusCode answer, bool atOnce)
    {
        position.ResaleSoldAtUtc = world.SoldAt;
        world.AddOffer(3);
        world.AcceptAnswer = answer;
        var turn = await TurnAsync();
        Assert.Equal(atOnce, turn.NeedsKlives);
        var alert = Assert.Single(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(40)));
        Assert.Equal("deliver:9001:accept", alert.Key);
        Assert.Contains("accept the sale", alert.Message);
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90)));

        world.AcceptAnswer = HttpStatusCode.OK;
        Assert.False(await PollAsync());
        Assert.True(world.Accepted);
        Assert.Equal("", position.DeliveryProblem);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, true)]
    [InlineData(HttpStatusCode.Unauthorized, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task WhenTheBotCantAgreeToCancel_KlivesIsNeverToldToSend(HttpStatusCode answer, bool atOnce)
    {
        position.ResaleSoldAtUtc = world.SoldAt;
        world.CancelAsked = true;
        world.CancelPingAnswer = answer;
        var turn = await TurnAsync();
        Assert.Equal(atOnce, turn.NeedsKlives);
        var alert = Assert.Single(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(40)));
        Assert.Equal("deliver:9001:cancel", alert.Key);
        Assert.Contains("Don't send the item", alert.Message);
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90)));
        Assert.Null(Bot.UnseenSaleAlert(Sold(), world.SoldAt, false, world.SoldAt.AddMinutes(60)));
        AssertNothingSent();
    }

    /// <summary>The position as the trade check leaves it once it has seen the sale.</summary>
    private PurchasedListing Sold()
    {
        (position.ResaleTradeId, position.ResaleSoldAtUtc) = (FakeTradeWorld.Trade, world.SoldAt);
        return position;
    }

    [Fact]
    public async Task WhileAnOfferWaitsForItsConfirmation_KlivesIsAskedToConfirmIt_NotToSendAnother()
    {
        await MakeAnUnconfirmedOfferAsync();
        position.ResaleSoldAtUtc = world.SoldAt;
        world.ConfirmationsUnreachable = true;
        var alert = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.SoldAt.AddMinutes(40)));
        Assert.Equal("deliver:9001:confirm", alert.Key);
        Assert.Contains("confirm the trade offer in the Steam app", alert.Message);

        world.ConfirmationsUnreachable = false;
        secret = null; // removed while the offer was waiting
        alert = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(maySend: false), world.SoldAt.AddMinutes(40)));
        Assert.Equal("deliver:9001:confirm", alert.Key);
        Assert.Contains("no Steam identity secret", alert.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShortBeforeTheDeadline_KlivesIsToldToLeaveIt(bool offerIsMade)
    {
        if (offerIsMade) { world.Accepted = true; world.AddOffer(9); world.ConfirmationLag = 50; await PollAsync(); }
        position.ResaleSoldAtUtc = world.SoldAt;
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(3);
        var turn = await TurnAsync();
        var alert = Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now));
        Assert.Equal("deliver:9001:late", alert.Key);
        Assert.Contains("Don't send or confirm it", alert.Message);
        Assert.Equal(offerIsMade, alert.Message.Contains("Cancel its trade offer"));
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.Now));
    }

    [Fact]
    public async Task AnOfferInAStateNobodyKnows_IsNotTakenForOver()
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 12;
        world.Now = world.Now.AddMinutes(5);
        Assert.False(await PollAsync());
        Assert.NotEqual("", position.DeliveryProblem);
        world.TradeState = "cancelled";
        await PollAsync();
        Assert.True(SaleSender.HasOpenDelivery(position)); // it may still be open, so the item isn't sold again
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
    }

    [Theory]
    [InlineData("elsewhere")]
    [InlineData("no confirmation")]
    [InlineData("buyer cancels")]
    public async Task ThatAnEarlierBuyerHasTheUnit_IsRemembered_UntilTheNextSaleIsReallyTakenOn(string trouble)
    {
        await PollAsync();
        world.Offers[position.DeliveryOfferId]["trade_offer_state"] = 3;
        await PollAsync();
        var failed = world.SellAgainToSomeoneElse();
        world.Offers.Clear();
        if (trouble == "elsewhere") world.AddOffer(9, partner: "12345");
        if (trouble == "no confirmation") world.ConfirmationsUnreachable = true;
        if (trouble == "buyer cancels") world.CancelAsked = true;
        await TurnAsync(failed);
        Assert.Equal(1, world.Count("tradeoffer/new/send"));
        Assert.True(SaleSender.BuyerTookTheUnit(position));
        Assert.Equal(trouble == "buyer cancels" ? "" : "x", position.DeliveryProblem.Length > 0 ? "x" : "");

        world.ConfirmationsUnreachable = false;
        world.Offers.Clear();
        if (trouble == "buyer cancels") return;
        await TurnAsync(failed); // the tries for the first sale don't count against this one, nor does its last one hold it up
        Assert.Equal(("9002", 1), (position.DeliveryTradeId, position.DeliveryAttempts));
        Assert.False(SaleSender.BuyerTookTheUnit(position));
    }

    [Fact]
    public async Task ASaleThatDroppedOutOfSight_KeepsItsProblem_AndKlivesHearsOfItInTime()
    {
        world.SignedOut = true;
        await PollAsync();
        string problem = position.DeliveryProblem;
        await Sender().TakeTurnAsync(position, null, null, true, CancellationToken.None);
        Assert.Equal(problem, position.DeliveryProblem);

        Sold();
        DateTime seen = world.SoldAt.AddMinutes(12);
        Assert.Null(Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(29))); // may still come back
        Assert.Null(Bot.UnseenSaleAlert(position, world.SoldAt.AddMinutes(38), false, world.SoldAt.AddMinutes(40))); // it is in sight
        var alert = Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(32))!.Value;
        Assert.Equal("deliver:9001:send", alert.Key); // the same as the ordinary one: Klives is asked once
        Assert.Contains("88 minutes are left", alert.Message);
        Assert.Contains("send it from the Trades page", alert.Message);
        Assert.Null(Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddHours(2)));

        (position.DeliveryTradeId, position.DeliveryOfferId) = ("9001", "7001");
        Assert.Contains("confirm it in the Steam app", Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(32))!.Value.Message);
        position.DeliveryConfirmedUtc = world.Now;
        Assert.Null(Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(32)));
        position.DeliveryTradeId = "8000"; // that was an earlier sale
        Assert.NotNull(Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(32)));
        position.LastTradeState = "resale:cancelled";
        Assert.Null(Bot.UnseenSaleAlert(position, seen, false, world.SoldAt.AddMinutes(32)));
    }

    [Fact]
    public async Task OnlyAConfirmationThatWasReallyAskedFor_CountsAsTheBots()
    {
        await MakeAnUnconfirmedOfferAsync(); // Steam never listed it, so nothing was asked
        Assert.False(position.DeliveryConfirmedByBot);
        Assert.Null(Bot.SentMessage(position, new("9001", false), false));

        world.LoseConfirmAnswer = true;
        await PollAsync();
        Assert.True(position.DeliveryConfirmedByBot); // written down before the request, so a lost answer doesn't hide it
        Assert.Equal(2, world.State(position.DeliveryOfferId));
    }

    [Fact]
    public void AConfirmationWhoseResultIsUnknown_IsToldAsThat_AndTheResultLater()
    {
        (position.DeliveryTradeId, position.DeliveryConfirmedByBot) = ("9001", true);
        var asked = Bot.SentMessage(position, new(null, false), false)!.Value;
        Assert.Contains("hasn't seen the result", asked.Message);
        position.DeliveryConfirmedUtc = world.Now;
        Assert.NotEqual(asked.Kind, Bot.SentMessage(position, new("9001", false), false)!.Value.Kind);
    }

    [Fact]
    public async Task AWrongClock_IsReadAgain_BeforeTheSecretGetsTheBlame()
    {
        (world.SteamClockAhead, world.ClockFailures) = (-300, 1);
        var sender = Sender();
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.Ready, sender.Status.State);
        Assert.Equal(2, world.Count("mobileconf/getlist"));
        Assert.DoesNotContain(waits, w => w > TimeSpan.FromSeconds(10)); // the times signed by the wrong clock are not waited for
    }

    [Fact]
    public async Task AnAnswerAboutASecretThatWasRemovedMeanwhile_ChangesNothing()
    {
        var sender = Sender();
        world.OnGetList = () => { world.OnGetList = null; secret = null; };
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.NotEqual(SaleSendingState.Ready, sender.Status.State);
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.NeedsSecret, sender.Status.State);
    }

    [Theory]
    [InlineData(null)] // CSFloat's trade doesn't say: the listing may well be up again
    [InlineData("listed")]
    [InlineData("delisted")]
    public void AfterACancelledSale_TheListingIsOnlyForgotten_WhenCSFloatSaysItIsGone(string? listing)
    {
        world.TradeState = "cancelled";
        var trade = world.TradeJson();
        trade["contract"]!["state"] = listing;
        Assert.Equal(TradeTransition.ResaleCancelled, TradeProgress.ApplyResaleTrade(position, trade, world.Now, 0.75));
        Assert.Equal(listing == "delisted" ? "" : FakeTradeWorld.Listing, position.CSFloatResaleListingID);
        if (listing == null) Assert.Equal(world.Now, position.NextExitReviewUtc); // the review asks
        Assert.Equal(TradeTransition.None, TradeProgress.ApplyResaleTrade(position, trade, world.Now, 0.75));
        if (listing == "delisted") return;
        position.LastTradeState = RelistReconciliation.InferredSoldState; // sold again, and that trade isn't in the list yet
        Assert.Equal(TradeTransition.None, TradeProgress.ApplyResaleTrade(position, trade, world.Now, 0.75));
        Assert.Equal(RelistReconciliation.InferredSoldState, position.LastTradeState);
    }

    [Theory]
    [InlineData("login lapsed")]
    [InlineData("offers unreadable")]
    public async Task ASaleKlivesHasAlreadySent_IsNotAskedForAgain_WhenTheBotCantCheck(string trouble)
    {
        Sold();
        loginLapsed = trouble == "login lapsed";
        world.OffersUnreadable = trouble == "offers unreadable";
        DateTime late = world.SoldAt.AddMinutes(40);
        Assert.Contains("send it from the Trades page", Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), late)).Message);
        (world.Accepted, world.LinkedOffer, world.LinkedState) = (true, world.AddOffer(2), 2); // Klives did, on CSFloat's page
        Assert.Empty(Bot.DeliveryAlerts(position, await TurnAsync(), late));
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90)));

        world.Accepted = false; // or straight on Steam: then CSFloat still wants the sale accepted
        Assert.Equal("deliver:9001:accept", Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), late)).Key);
        // Also when CSFloat can't be read any more by then.
        var unseen = Bot.UnseenSaleAlert(position, world.SoldAt.AddMinutes(20), true, late)!.Value;
        Assert.Equal("deliver:9001:accept", unseen.Key);
        Assert.Contains("accept the sale", unseen.Message);
        Assert.Null(Bot.UnseenSaleAlert(new() { CurrentStrategicStage = position.CurrentStrategicStage, LastTradeState = "resale:queued", ResaleTradeId = "9001", ResaleSoldAtUtc = world.SoldAt }, world.SoldAt.AddMinutes(20), true, late)); // sent, nothing known to be wrong
    }

    [Fact]
    public async Task InTheLastMinutes_NobodyIsToldToSendOrConfirm_WhateverHappensNext()
    {
        await MakeAnUnconfirmedOfferAsync();
        Sold();
        world.Now = world.SoldAt + RelistReconciliation.SendDeadline - TimeSpan.FromMinutes(4);
        var first = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now));
        world.Now = world.Now.AddSeconds(90);
        var next = Assert.Single(Bot.DeliveryAlerts(position, await TurnAsync(), world.Now)); // the bot has taken its offer back
        Assert.Contains("cancelled on Steam", position.DeliveryProblem);
        Assert.Equal((first.Key, "deliver:9001:late"), (next.Key, first.Key)); // so Klives hears it once
        Assert.Contains("Don't send or confirm it", next.Message);

        position.DeliveryProblem = "x";
        foreach (var help in new[] { DeliveryHelp.Send, DeliveryHelp.Confirm, DeliveryHelp.SendAgain })
            foreach (int minutes in new[] { 116, 125 })
            {
                position.DeliveryHelp = help;
                Assert.Contains("Don't send", Assert.Single(Bot.DeliveryAlerts(position, new("9001", true), world.SoldAt.AddMinutes(minutes))).Message);
            }
        position.DeliveryProblem = "";
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(116)));
        Assert.NotNull(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(114)));
    }

    [Theory]
    [InlineData(DeliveryHelp.Look)]
    [InlineData(DeliveryHelp.SendAgain)]
    public void TheReminder_DoesntContradictWhatKlivesWasAskedToDo(DeliveryHelp help)
    {
        Sold();
        Assert.NotNull(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90)));
        (position.DeliveryProblem, position.DeliveryHelp) = ("x", help);
        Assert.Null(Bot.WaitingTradeReminder(position, world.TradeJson(), world.SoldAt.AddMinutes(90)));
    }

    [Theory]
    [InlineData(2, "listed")]
    [InlineData(2, "delisted")] // the listing's id is forgotten in the same moment
    [InlineData(3, "listed")]
    public async Task TheOfferKlivesMadeForASaleTheBotNeverGotHoldOf_IsTakenBackWhenItIsCancelled(int state, string listing)
    {
        loginLapsed = true;
        await PollAsync();
        Assert.Equal("", position.DeliveryTradeId);
        string byHand = world.AddOffer(state);
        (world.LinkedOffer, world.LinkedState, world.Accepted) = (byHand, 2, true); // CSFloat can be behind Steam
        world.TradeState = "cancelled";
        var trade = world.TradeJson();
        trade["contract"]!["state"] = listing;
        Assert.Equal(TradeTransition.ResaleCancelled, TradeProgress.ApplyResaleTrade(position, trade, world.Now, 0.75));
        Assert.True(SaleSender.HasOpenDelivery(position)); // not sold again before this is settled
        var turn = await Sender().TakeTurnAsync(position, trade, null, true, CancellationToken.None);
        Assert.Contains("can still accept it without paying", Assert.Single(Bot.DeliveryAlerts(position, turn, world.Now)).Message);

        loginLapsed = false;
        turn = await Sender().TakeTurnAsync(position, trade, null, true, CancellationToken.None);
        Assert.Equal(state == 2 ? 6 : 3, world.State(byHand));
        Assert.Equal(state == 3, SaleSender.BuyerTookTheUnit(position));
        Assert.Equal(state == 3 ? 1 : 0, Bot.DeliveryAlerts(position, turn, world.Now).Count);
        TradeProgress.ApplyResaleTrade(position, trade, world.Now, 0.75); // still in the list, again and again
        Assert.Equal(state == 3 ? "9001" : "", position.DeliveryTradeId);
    }

    [Fact]
    public void ACancelledSaleWithoutAnOpenOffer_LeavesNoRecord()
    {
        world.TradeState = "cancelled";
        TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now, 0.75);
        Assert.Equal("", position.DeliveryTradeId);
        position.LastTradeState = "resale:queued";
        (world.LinkedOffer, world.LinkedState) = ("7009", 6);
        TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now, 0.75);
        Assert.Equal("", position.DeliveryTradeId);
    }

    [Fact]
    public void TheTwoHours_CountFromTheSaleItself_NotFromWhenItWasNoticed()
    {
        (position.LastTradeState, position.ResaleTradeId, position.ResaleSoldAtUtc) = (RelistReconciliation.InferredSoldState, "", world.SoldAt.AddMinutes(60));
        TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.SoldAt.AddMinutes(75), 0.75);
        Assert.Equal(world.SoldAt, position.ResaleSoldAtUtc);
    }

    [Fact]
    public async Task ACancellationThatWentThroughAlready_IsNoTrouble()
    {
        world.CancelAsked = true;
        var list = world.TradeJson(full: false);
        world.TradeState = "cancelled"; // the list is a moment behind
        world.CancelPingAnswer = HttpStatusCode.BadRequest;
        Assert.False((await Sender().TakeTurnAsync(position, null, list, true, CancellationToken.None)).NeedsKlives);
        Assert.Equal("", position.DeliveryProblem);
    }

    [Fact]
    public async Task OneRefusalOfASecretThatWorked_IsntTheLastWord()
    {
        var sender = Sender();
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        world.SteamSecret = OtherSecret;
        var trade = world.TradeJson();
        Assert.False((await sender.TakeTurnAsync(position, null, trade, true, CancellationToken.None)).NeedsKlives);
        Assert.True((await sender.TakeTurnAsync(position, null, trade, true, CancellationToken.None)).NeedsKlives);
        AssertNothingSent();
    }

    [Fact]
    public async Task ACheckThatWasCutShort_CountsAsAProblem()
    {
        var sender = Sender();
        using var limit = new CancellationTokenSource();
        world.OnGetList = () => { limit.Cancel(); limit.Token.ThrowIfCancellationRequested(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.RefreshStatusAsync(true, limit.Token));
        Assert.Equal(SaleSendingState.Problem, sender.Status.State);
    }

    [Fact]
    public async Task WithSendingOff_AnEarlierSalesTrouble_IsNotTheNextOnes()
    {
        (position.DeliveryProblem, position.DeliveryHelp) = ("the buyer asked to cancel, and the bot couldn't agree to it", DeliveryHelp.AgreeToCancel);
        await PollAsync(maySend: false);
        Assert.Equal("", position.DeliveryProblem);
        Assert.NotNull(Bot.WaitingTradeReminder(Sold(), world.TradeJson(), world.SoldAt.AddMinutes(90)));
    }

    [Fact]
    public async Task SwitchingSendingOffInTheMiddleOfASale_IsToldAtOnce()
    {
        Sold();
        loginLapsed = true;
        var turn = await TurnAsync(); // Klives has heard by now that the bot sends it
        Assert.Empty(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(5)));
        turn = await Sender().TakeTurnAsync(position, null, world.TradeJson(), false, CancellationToken.None);
        var alert = Assert.Single(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(5)));
        Assert.Contains("send it from the Trades page", alert.Message);
        Assert.DoesNotContain("keeps trying", alert.Message);
        (world.Accepted, world.LinkedOffer, world.LinkedState) = (true, world.AddOffer(2), 2); // and Klives did
        turn = await Sender().TakeTurnAsync(position, null, world.TradeJson(), false, CancellationToken.None);
        Assert.Empty(Bot.DeliveryAlerts(position, turn, world.SoldAt.AddMinutes(40)));
        AssertNothingSent();
    }

    [Fact]
    public async Task AnOfferTakenBackForACancellationTheBotAgreedTo_DoesntComeBackOnRecord()
    {
        await PollAsync();
        string offer = position.DeliveryOfferId;
        Assert.NotEqual("", offer);
        world.CancelAsked = true;
        await PollAsync();
        Assert.Equal((6, ""), (world.State(offer), position.DeliveryTradeId));
        world.TradeState = "cancelled";
        (world.LinkedOffer, world.LinkedState) = (offer, 2); // CSFloat hasn't heard yet
        position.LastTradeState = "resale:queued";
        TradeProgress.ApplyResaleTrade(position, world.TradeJson(), world.Now, 0.75);
        Assert.False(SaleSender.HasOpenDelivery(position));
    }

    [Fact]
    public async Task ACheckThatWasCutShort_SaysNothingAboutASecretEnteredMeanwhile()
    {
        var sender = Sender();
        using var limit = new CancellationTokenSource();
        world.OnGetList = () =>
        {
            secret = OtherSecret;
            limit.Cancel();
            limit.Token.ThrowIfCancellationRequested();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.RefreshStatusAsync(true, limit.Token));
        Assert.NotEqual(SaleSendingState.Problem, sender.Status.State);
    }

    // ───────── Handing over the secret ─────────

    private const string OtherSecret = "FBMSERAPDg0MCwoJCAcGBQQDAgE=";
    private readonly List<string> stored = new();

    private Task<(SecretEntry Outcome, string Message)> HandOverAsync(string? text, string? owner = null, SaleSender? sender = null, bool enabled = true, bool storeWorks = true) =>
        (sender ?? Sender()).TakeSecretAsync(text, owner, enabled, s => { if (storeWorks) stored.Add(secret = Convert.ToBase64String(s)); return Task.FromResult(storeWorks); }, CancellationToken.None);

    [Theory]
    [InlineData(FakeTradeWorld.Secret, null)]
    [InlineData(" \"AQIDBAUGBwgJCgsMDQ4PEBESExQ\" ", FakeTradeWorld.Us)] // copied with its quotes and without the padding
    public async Task ASecretSteamAccepts_IsSaved_AndSendingIsOnAtOnce(string text, string? owner)
    {
        var sender = Sender();
        var (outcome, message) = await HandOverAsync(text, owner, sender);
        Assert.Equal(SecretEntry.Works, outcome);
        Assert.Equal(FakeTradeWorld.Secret, Assert.Single(stored));
        Assert.Equal(SaleSendingState.Ready, sender.Status.State);
        Assert.DoesNotContain("AQID", message);
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(1, world.Count("mobileconf/getlist")); // it was tried a moment ago
        Assert.Equal(0, world.Count("mobileconf/ajaxop"));
    }

    [Theory]
    [InlineData(OtherSecret, null, "identity_secret, not shared_secret")]
    [InlineData(FakeTradeWorld.Secret, FakeTradeWorld.Stranger, "another Steam account")]
    [InlineData("R12345", null, "28 characters")]
    [InlineData(null, null, "28 characters")]
    public async Task ASecretThatIsntTheAccounts_IsNotSaved_AndTheReasonIsSaid(string? text, string? owner, string why)
    {
        var (outcome, message) = await HandOverAsync(text, owner);
        Assert.Equal(SecretEntry.Refused, outcome);
        Assert.Contains(why, message);
        Assert.Empty(stored);
        if (text != null) Assert.DoesNotContain(text, message);
    }

    [Fact]
    public async Task ASecretThatCantBeTried_IsSaved_AndTriedAgainAtTheNextCheck()
    {
        world.ConfirmationsUnreachable = true;
        secret = null;
        var sender = Sender();
        var (outcome, message) = await HandOverAsync(FakeTradeWorld.Secret, sender: sender);
        Assert.Equal(FakeTradeWorld.Secret, Assert.Single(stored));
        Assert.Equal(SecretEntry.SavedUntested, outcome);
        Assert.Contains("couldn't be tried", message);
        Assert.Equal(SaleSendingState.Problem, sender.Status.State);
        world.ConfirmationsUnreachable = false;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.Ready, sender.Status.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // also when the saved one couldn't be tried either, e.g. because the Steam login has lapsed
    public async Task ASecretThatCantBeTried_NeverReplacesTheOneThatIsThere(bool savedOneWorked)
    {
        var sender = Sender();
        world.ConfirmationsUnreachable = !savedOneWorked;
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        var before = sender.Status.State;
        world.ConfirmationsUnreachable = true;
        Assert.Equal(SecretEntry.NotSaved, (await HandOverAsync(OtherSecret, sender: sender)).Outcome);
        Assert.Empty(stored);
        Assert.Equal(before, sender.Status.State);
    }

    [Fact]
    public async Task WhenTheServerCantSaveIt_OrSendingIsOff_ThatIsSaid()
    {
        var sender = Sender();
        Assert.Equal(SecretEntry.NotSaved, (await HandOverAsync(FakeTradeWorld.Secret, sender: sender, storeWorks: false)).Outcome);
        Assert.NotEqual(SaleSendingState.Ready, sender.Status.State);
        await sender.RefreshStatusAsync(false, CancellationToken.None);
        var (outcome, message) = await HandOverAsync(FakeTradeWorld.Secret, sender: sender, enabled: false);
        Assert.Equal(SecretEntry.Works, outcome);
        Assert.Contains("switched off", message);
        Assert.Equal(SaleSendingState.Off, sender.Status.State);
    }

    [Fact]
    public void TheRouteThatTakesTheSecret_IsKeptOutOfTheRequestLog()
    {
        Bot.MarkSecretRoutes();
        Assert.True(Omnipotent.Services.KliveAPI.KliveAPI.IsSensitiveSettingsRoute(Bot.IdentitySecretRoutePath));
        Assert.True(Omnipotent.Services.KliveAPI.KliveAPI.IsSensitiveSettingsRoute(Bot.RemoveIdentitySecretRoutePath));
        Assert.False(Omnipotent.Services.KliveAPI.KliveAPI.IsSensitiveSettingsRoute("/cs2arbitragebot/status"));
    }

    [Fact]
    public void TheSwitch_IsAnOrdinarySetting()
    {
        Assert.False(OmniGlobalSettingsManager.IsCredentialName(Bot.AutoSendSalesSettingName));
    }

    [Fact]
    public async Task ThePagesCopy_LeavesOutTheBuyerAndTheTrade_ButKeepsWhatHappened()
    {
        await PollAsync();
        string full = Bot.AnalyticsJson(new { AllPurchasedItems = new[] { position } });
        foreach (string page in new[] { full, Bot.CompactAnalyticsJson(full) })
        {
            Assert.DoesNotContain(FakeTradeWorld.Buyer, page);
            Assert.DoesNotContain("\"" + position.DeliveryOfferId + "\"", page);
            Assert.DoesNotContain("\"" + FakeTradeWorld.Trade + "\"", page);
            Assert.Contains(nameof(PurchasedListing.DeliveryConfirmedUtc), page);
        }
        Assert.Contains(FakeTradeWorld.Buyer, Newtonsoft.Json.JsonConvert.SerializeObject(position)); // the saved record keeps them
    }

    // ───────── The signature ─────────

    [Fact]
    public void TheSignature_MatchesAnIndependentImplementation()
    {
        // Worked out separately with Python's hmac, hashlib and struct, for a made-up secret.
        Assert.Equal("YcQ2fHffTJRKwmBpepDsCw04CIE=", SteamTradeDesk.Sign(SteamTradeDesk.ReadIdentitySecret(FakeTradeWorld.Secret)!, 1700000000, "conf"));
        Assert.Equal("android:6d3f10d9-6369-a1ae-97a0-94df28b95192", SteamTradeDesk.DerivedDeviceId(FakeTradeWorld.Us));
    }

    [Theory]
    [InlineData("\"AQIDBAUGBwgJCgsMDQ4PEBESExQ=\"")]
    [InlineData(" AQIDBAUGBwgJCgsMDQ4PEBESExQ \n")]
    public void ASecretCopiedWithQuotesOrWithoutPadding_IsRead(string text) =>
        Assert.Equal(Convert.FromBase64String(FakeTradeWorld.Secret), SteamTradeDesk.ReadIdentitySecret(text));

    [Fact]
    public void SteamsAnswerToAVisitorWhoIsntSignedIn_IsNotTakenForARefusedSecret()
    {
        var answer = SteamTradeDesk.ReadConfirmationList(HttpStatusCode.OK, "{\"success\":false,\"needauth\":true}"); // as steamcommunity.com answered on 30 December 2026
        Assert.False(answer.Ok);
        Assert.False(answer.Definite);
    }
}
