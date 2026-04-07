namespace CryptoTrader.Core;

public interface IExchangeClient
{
	ExchangeName Name { get; }
	decimal TakerFeeRate { get; }
	string MarginAsset { get; }

	Task InitializeAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default);
	Task<bool> PingAsync(CancellationToken cancellationToken = default);
	Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken cancellationToken = default);
	Task<IReadOnlyList<SymbolMarketSnapshot>> GetMarketSnapshotsAsync(CancellationToken cancellationToken = default);
	Task<Ticker> GetTickerAsync(string symbol, CancellationToken cancellationToken = default);
	Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default);
	Task<bool> CancelOrderAsync(string symbol, string orderId, CancellationToken cancellationToken = default);
	Task<decimal> GetAvailableMarginAsync(string asset, CancellationToken cancellationToken = default);
	Task<IReadOnlyList<Position>> GetPositionsAsync(string? symbol = null, CancellationToken cancellationToken = default);
	Task<FundingRate> GetFundingRateAsync(string symbol, CancellationToken cancellationToken = default);
	Task<InstrumentInfo> GetInstrumentInfoAsync(string symbol, CancellationToken cancellationToken = default);
}
