namespace CryptoTrader.Core;

public sealed record Ticker(
	string Symbol,
	decimal BidPrice,
	decimal AskPrice,
	decimal MarkPrice,
	ExchangeName Exchange,
	DateTimeOffset Timestamp);

public sealed record OrderRequest(
	string Symbol,
	OrderSide Side,
	OrderType Type,
	decimal Quantity,
	decimal? Price = null);

public sealed record OrderResult(
	string OrderId,
	bool Accepted,
	decimal ExecutedQuantity,
	decimal AveragePrice,
	string Message);

public sealed record ArbitrageOpportunity(
	string Symbol,
	ExchangeName BuyExchange,
	ExchangeName SellExchange,
	decimal BuyPrice,
	decimal SellPrice,
	decimal NetSpreadRate,
	decimal Quantity,
	decimal FundingDiff,
	DateTimeOffset Timestamp);

public sealed record TradeRecord(
	string Symbol,
	ExchangeName BuyExchange,
	ExchangeName SellExchange,
	decimal BuyFillPrice,
	decimal SellFillPrice,
	decimal Quantity,
	decimal EstimatedPnl,
	bool Success,
	string? FailureReason,
	DateTimeOffset ExecutedAt);

public sealed record Position(
	string Symbol,
	ExchangeName Exchange,
	decimal Size,
	decimal EntryPrice,
	decimal UnrealizedPnl,
	DateTimeOffset Timestamp);

public sealed record FundingRate(
	string Symbol,
	ExchangeName Exchange,
	decimal Rate,
	DateTimeOffset NextFundingTime);

public sealed record SymbolMarketSnapshot(
	string Symbol,
	ExchangeName Exchange,
	decimal LastPrice,
	decimal QuoteVolume24h,
	decimal PriceChangePercent24h);

public sealed record InstrumentInfo(
	string Symbol,
	ExchangeName Exchange,
	decimal MinQuantity,
	decimal QuantityStep,
	decimal TickSize,
	decimal ContractSize,
	int QuantityDecimals,
	int PriceDecimals);
