using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Portfolio;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;
using Omnipotent.Tests.AuditFixes.R04_FirmCore;

namespace Omnipotent.Tests.AuditFixes.H3Rest;

/// <summary>Selling part of Klives's own coins through the firm does not turn the rest into the platform's exposure.
/// Limits: 5,000 gross, 4,000 at Kraken; BTC is worth 100.</summary>
public class PartialSaleExposureTests : TempDbTests
{
    private static readonly string Account = FirmLedger.AccountFor(VenueId.Kraken, TradingEnvironment.Live);
    private readonly string btc = Instrument.MakeId(AssetClass.Crypto, "BTC", "USD");
    private readonly InstrumentMaster instruments;
    private readonly FirmLedger ledger;
    private readonly SessionExposureGuard guard;
    private readonly LiveBook book = new();

    public PartialSaleExposureTests()
    {
        instruments = new InstrumentMaster(new InstrumentRepository(Db), new VenueRegistry());
        instruments.LoadAsync().GetAwaiter().GetResult();
        ledger = new FirmLedger(new LedgerRepository(Db), new ReconciliationRepository(Db), instruments);
        guard = new SessionExposureGuard(() => new RiskLimits { MaxGrossExposure = 5_000m, MaxVenueExposure = 4_000m }, instruments,
            (_, _) => Task.FromResult(100m), _ => Task.CompletedTask);
    }

    private Task AdoptAsync(decimal quantity) =>
        ledger.AdoptExternalHoldingAsync(VenueId.Kraken, TradingEnvironment.Live, btc, ExposureKind.Inventory, quantity, 100m);

    private Task FirmFillAsync(OrderSide side, decimal quantity) => ledger.BookFillAsync(new FirmOrder
    {
        Id = Guid.NewGuid().ToString("N"), ClientReference = "c", ProposalId = "p", RiskDecisionId = "d", InstrumentId = btc, Venue = VenueId.Kraken,
        Environment = TradingEnvironment.Live, AccountId = Account, Side = side, Type = OrderType.Market, Quantity = quantity, VenueSymbol = "XBTUSD"
    }, quantity, 100m, 0m);

    private async Task<string?> RefusalAsync(decimal quantity, decimal atKraken, decimal booked)
    {
        var view = new FirmPortfolioView { ReportingCurrency = "USD", AsOfUtc = DateTime.UtcNow };
        view.Lines.Add(new PortfolioLine
        {
            InstrumentId = btc, DisplayName = "BTC", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, Exposure = ExposureKind.Inventory,
            Quantity = booked, VenueQuantity = atKraken, Notional = booked * 100m
        });
        var run = SessionLimitsTests.KrakenRead(DateTime.UtcNow.AddSeconds(1));
        // What reconciliation reports of a position with platform fills that the venue holds more of.
        if (atKraken > booked) run.UnbookedValue[btc] = (atKraken - booked) * 100m;
        Assert.True(guard.Observe(new RiskPortfolioState { RatesToReporting = new() { ["USD"] = 1m } }, run, Array.Empty<VenueMarginPosition>(),
            PlatformExposure.From(view, ledger, instruments, new[] { book })));
        return (await guard.AdmitAsync(new OrderRequest
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = quantity
        }, 0m)).Refusal;
    }

    [Fact]
    public async Task TheRestOfHisCoinsDoesNotCount_AlsoAfterARestart()
    {
        await AdoptAsync(100m);
        await FirmFillAsync(OrderSide.Sell, 1m);
        Assert.Null(await RefusalAsync(0.5m, 99m, 99m));
        Assert.True(ledger.HasPlatformFills(Account, btc));   // reconciliation still holds it to its own record

        await ledger.RehydrateAsync();
        Assert.Equal(99m, ledger.GetPosition(Account, btc)!.Quantity);
        Assert.True(ledger.HasPlatformFills(Account, btc));
        Assert.False(ledger.HasPlatformAdditions(Account, btc));
        Assert.Null(await RefusalAsync(0.5m, 99m, 99m));
    }

    [Fact]
    public async Task WhatASessionHoldsOfThatCoinStillCounts()
    {
        await AdoptAsync(100m);
        await FirmFillAsync(OrderSide.Sell, 1m);
        book.Positions["BTCUSDT"] = new PaperBookPosition { Symbol = "BTCUSDT", Qty = 39.9m, AveragePrice = 100m };
        Assert.NotNull(await RefusalAsync(0.5m, 138.9m, 99m));   // 3,990 + 50, whoever's the unbooked coins are
        Assert.Null(await RefusalAsync(0.1m, 138.9m, 99m));
    }

    [Fact]
    public async Task ABuyCountsTheWholePosition_UntilItGoesFlat()
    {
        await AdoptAsync(100m);
        await FirmFillAsync(OrderSide.Buy, 1m);
        await FirmFillAsync(OrderSide.Sell, 2m);
        Assert.NotNull(await RefusalAsync(0.5m, 99m, 99m));
        await ledger.RehydrateAsync();
        Assert.True(ledger.HasPlatformAdditions(Account, btc));

        await FirmFillAsync(OrderSide.Sell, 99m);
        Assert.False(ledger.HasPlatformAdditions(Account, btc));
        await AdoptAsync(100m);
        Assert.Null(await RefusalAsync(0.5m, 100m, 100m));

        // Selling more than is held leaves a position the platform made.
        await FirmFillAsync(OrderSide.Sell, 101m);
        Assert.True(ledger.HasPlatformAdditions(Account, btc));
    }
}
