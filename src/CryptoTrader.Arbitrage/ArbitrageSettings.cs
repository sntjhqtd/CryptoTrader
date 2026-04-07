namespace CryptoTrader.Arbitrage;

public sealed class ArbitrageSettings
{
	public List<string> Symbols { get; init; } = ["BTCUSDT", "ETHUSDT"];
	public bool AutoDiscoverSymbols { get; init; } = true;
	public bool AutoRefreshTrackedSymbols { get; init; } = true;
	public int MinSymbolExchangeCount { get; init; } = 2;
	public int MaxTrackedSymbols { get; init; } = 500;
	public int SymbolRefreshIntervalMinutes { get; init; } = 20;
	public string QuoteAsset { get; init; } = "USDT";
	public List<string> ExcludedSymbols { get; init; } = [];
	public decimal Min24hQuoteVolume { get; init; } = 3_000_000m;
	public int ExcludeTopLiquidityCount { get; init; } = 20;
	public decimal MinNetSpreadRate { get; init; } = 0.0012m;
	public decimal SlippageRate { get; init; } = 0.0002m;
	public decimal BaseOrderQuantity { get; init; } = 0.01m;
	public decimal MaxNotionalPerTrade { get; init; } = 10_000m;
	public decimal MinAvailableMargin { get; init; } = 100m;
	public decimal MaxPositionSize { get; init; } = 0.5m;
	public decimal MaxFundingRateAbsolute { get; init; } = 0.002m;
	public bool UseWebSocketTicker { get; init; } = true;
	public int WebSocketReconnectDelayMs { get; init; } = 3000;
	public int MaxStaleDataMs { get; init; } = 30000;
	public int OpportunityPublishCooldownMs { get; init; } = 1000;
	public int MaxOpportunitiesPerScan { get; init; } = 5;
	public bool AutoExecute { get; init; }
	public bool DryRun { get; init; } = true;

	public ArbitrageSettings WithSymbols(IEnumerable<string> symbols)
	{
		return new ArbitrageSettings
		{
			Symbols = symbols.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
			AutoDiscoverSymbols = AutoDiscoverSymbols,
			AutoRefreshTrackedSymbols = AutoRefreshTrackedSymbols,
			MinSymbolExchangeCount = MinSymbolExchangeCount,
			MaxTrackedSymbols = MaxTrackedSymbols,
			SymbolRefreshIntervalMinutes = SymbolRefreshIntervalMinutes,
			QuoteAsset = QuoteAsset,
			ExcludedSymbols = [.. ExcludedSymbols],
			Min24hQuoteVolume = Min24hQuoteVolume,
			ExcludeTopLiquidityCount = ExcludeTopLiquidityCount,
			MinNetSpreadRate = MinNetSpreadRate,
			SlippageRate = SlippageRate,
			BaseOrderQuantity = BaseOrderQuantity,
			MaxNotionalPerTrade = MaxNotionalPerTrade,
			MinAvailableMargin = MinAvailableMargin,
			MaxPositionSize = MaxPositionSize,
			MaxFundingRateAbsolute = MaxFundingRateAbsolute,
			UseWebSocketTicker = UseWebSocketTicker,
			WebSocketReconnectDelayMs = WebSocketReconnectDelayMs,
			MaxStaleDataMs = MaxStaleDataMs,
			OpportunityPublishCooldownMs = OpportunityPublishCooldownMs,
			MaxOpportunitiesPerScan = MaxOpportunitiesPerScan,
			AutoExecute = AutoExecute,
			DryRun = DryRun
		};
	}
}
