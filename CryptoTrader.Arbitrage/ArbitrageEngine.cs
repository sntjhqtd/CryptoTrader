using System.Threading.Channels;
using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

public sealed class ArbitrageEngine
{
	private sealed record CachedValue<T>(T Value, DateTimeOffset CachedAt);

	private readonly IReadOnlyList<IExchangeClient> _clients;
	private readonly ArbitrageSettings _settings;
	private readonly Dictionary<ExchangeName, IExchangeClient> _clientMap;
	private readonly Dictionary<string, CachedValue<Ticker>> _tickerCache = [];
	private readonly Dictionary<string, CachedValue<FundingRate>> _fundingCache = [];
	private readonly Dictionary<string, DateTimeOffset> _lastPublishedAt = [];
	private readonly object _cacheLock = new();
	private readonly Channel<ArbitrageOpportunity> _opportunityChannel = Channel.CreateUnbounded<ArbitrageOpportunity>();
	private WebSocketTickerHub _wsTickerHub;
	private IReadOnlyList<string> _trackedSymbols;
	private bool _started;

	public ExecutionStats Stats { get; } = new();

	public ArbitrageEngine(IEnumerable<IExchangeClient> clients, ArbitrageSettings settings)
	{
		_clients = clients.ToList();
		_settings = settings;
		_clientMap = _clients.ToDictionary(client => client.Name);
		_trackedSymbols = _settings.Symbols.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		_wsTickerHub = CreateTickerHub(_trackedSymbols);
	}

	public async Task StartAsync()
	{
		if (_started)
		{
			return;
		}

		if (_settings.UseWebSocketTicker)
		{
			await _wsTickerHub.StartAsync();
		}

		_started = true;
	}

	public async Task StopAsync()
	{
		if (!_started)
		{
			return;
		}

		await _wsTickerHub.StopAsync();
		_started = false;
	}

	public async Task<bool> HealthCheckAsync(CancellationToken cancellationToken = default)
	{
		foreach (var client in _clients)
		{
			try
			{
				if (!await client.PingAsync(cancellationToken))
				{
					return false;
				}
			}
			catch
			{
				return false;
			}
		}

		return true;
	}

	public Task<IReadOnlyList<ArbitrageOpportunity>> FindOpportunitiesAsync(CancellationToken cancellationToken = default)
	{
		var opportunities = _trackedSymbols
			.SelectMany(EvaluateSymbolOpportunities)
			.OrderByDescending(opportunity => opportunity.NetSpreadRate)
			.Take(_settings.MaxOpportunitiesPerScan)
			.ToList();

		return Task.FromResult<IReadOnlyList<ArbitrageOpportunity>>(opportunities);
	}

	public ValueTask<ArbitrageOpportunity> WaitForOpportunityAsync(CancellationToken cancellationToken = default)
	{
		return _opportunityChannel.Reader.ReadAsync(cancellationToken);
	}

	public async Task<bool> UpdateTrackedSymbolsAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
	{
		var normalized = symbols
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (_trackedSymbols.SequenceEqual(normalized, StringComparer.OrdinalIgnoreCase))
		{
			return false;
		}

		_trackedSymbols = normalized;
		TrimCaches(normalized);
		foreach (var client in _clients)
		{
			try
			{
				await client.InitializeAsync(_trackedSymbols, cancellationToken);
			}
			catch
			{
				// 忽略单个交易所更新失败
			}
		}
		if (_started && _settings.UseWebSocketTicker)
		{
			await _wsTickerHub.UpdateSymbolsAsync(_trackedSymbols, cancellationToken);
		}

		return true;
	}

	public async Task<TradeRecord> ExecuteOpportunityAsync(
		ArbitrageOpportunity opportunity,
		CancellationToken cancellationToken = default)
	{
		var buyClient = _clientMap[opportunity.BuyExchange];
		var sellClient = _clientMap[opportunity.SellExchange];

		// 执行前风控检查
		var buyMargin = await buyClient.GetAvailableMarginAsync(buyClient.MarginAsset, cancellationToken);
		var sellMargin = await sellClient.GetAvailableMarginAsync(sellClient.MarginAsset, cancellationToken);
		if (buyMargin < _settings.MinAvailableMargin || sellMargin < _settings.MinAvailableMargin)
		{
			throw new ExchangeClientException(
				$"保证金不足。买入端={buyClient.Name}:{buyMargin:F2}，卖出端={sellClient.Name}:{sellMargin:F2}");
		}

		var expectedNotional = opportunity.BuyPrice * opportunity.Quantity;
		if (expectedNotional > _settings.MaxNotionalPerTrade)
		{
			throw new ExchangeClientException(
				$"名义价值 {expectedNotional:F2} 超过上限 {_settings.MaxNotionalPerTrade:F2}");
		}

		// 仓位暴露检查
		var buyNet = await GetNetPositionAsync(buyClient, opportunity.Symbol, cancellationToken);
		var sellNet = await GetNetPositionAsync(sellClient, opportunity.Symbol, cancellationToken);
		if (Math.Abs(buyNet + opportunity.Quantity) > _settings.MaxPositionSize
			|| Math.Abs(sellNet - opportunity.Quantity) > _settings.MaxPositionSize)
		{
			throw new ExchangeClientException(
				$"仓位超限。买入净仓={buyNet:F4}，卖出净仓={sellNet:F4}");
		}

		// 双腿并发下单
		var buyTask = buyClient.PlaceOrderAsync(
			new OrderRequest(opportunity.Symbol, OrderSide.Buy, OrderType.Market, opportunity.Quantity),
			cancellationToken);
		var sellTask = sellClient.PlaceOrderAsync(
			new OrderRequest(opportunity.Symbol, OrderSide.Sell, OrderType.Market, opportunity.Quantity),
			cancellationToken);

		OrderResult? buyResult = null;
		OrderResult? sellResult = null;
		Exception? buyException = null;
		Exception? sellException = null;

		try { buyResult = await buyTask; } catch (Exception ex) { buyException = ex; }
		try { sellResult = await sellTask; } catch (Exception ex) { sellException = ex; }

		// 任一腿失败时执行回滚
		if (buyException != null && sellResult != null)
		{
			await TryRollbackAsync(sellClient, opportunity.Symbol, OrderSide.Buy, opportunity.Quantity, cancellationToken);
			Stats.RecordFailure();
			throw new ExchangeClientException($"买入腿失败（{buyException.Message}）；卖出腿已反向回补。");
		}

		if (sellException != null && buyResult != null)
		{
			await TryRollbackAsync(buyClient, opportunity.Symbol, OrderSide.Sell, opportunity.Quantity, cancellationToken);
			Stats.RecordFailure();
			throw new ExchangeClientException($"卖出腿失败（{sellException.Message}）；买入腿已反向回补。");
		}

		if (buyException != null || sellException != null)
		{
			Stats.RecordFailure();
			throw new ExchangeClientException(
				$"双腿都失败。买入={buyException?.Message}，卖出={sellException?.Message}");
		}

		var pnl = EstimatePnl(
			buyResult!.AveragePrice, sellResult!.AveragePrice, opportunity.Quantity,
			buyClient.TakerFeeRate, sellClient.TakerFeeRate);

		var trade = new TradeRecord(
			Symbol: opportunity.Symbol,
			BuyExchange: opportunity.BuyExchange,
			SellExchange: opportunity.SellExchange,
			BuyFillPrice: buyResult.AveragePrice,
			SellFillPrice: sellResult.AveragePrice,
			Quantity: opportunity.Quantity,
			EstimatedPnl: pnl,
			Success: true,
			FailureReason: null,
			ExecutedAt: DateTimeOffset.UtcNow);

		Stats.RecordTrade(trade);
		return trade;
	}

	private void OnTickerReceived(Ticker ticker)
	{
		var cacheKey = BuildCacheKey(ticker.Exchange, ticker.Symbol);
		lock (_cacheLock)
		{
			_tickerCache[cacheKey] = new CachedValue<Ticker>(ticker, DateTimeOffset.UtcNow);
		}

		foreach (var opportunity in EvaluateSymbolOpportunities(ticker.Symbol))
		{
			if (_opportunityChannel.Writer.TryWrite(opportunity))
			{
				Stats.RecordOpportunity();
			}
		}
	}

	private void OnFundingRateReceived(FundingRate fundingRate)
	{
		var cacheKey = BuildCacheKey(fundingRate.Exchange, fundingRate.Symbol);
		lock (_cacheLock)
		{
			_fundingCache[cacheKey] = new CachedValue<FundingRate>(fundingRate, DateTimeOffset.UtcNow);
		}

		foreach (var opportunity in EvaluateSymbolOpportunities(fundingRate.Symbol))
		{
			if (_opportunityChannel.Writer.TryWrite(opportunity))
			{
				Stats.RecordOpportunity();
			}
		}
	}

	private IReadOnlyList<ArbitrageOpportunity> EvaluateSymbolOpportunities(string symbol)
	{
		var tickers = GetFreshTickers(symbol);
		if (tickers.Count < 2)
		{
			return [];
		}

		var bestAsk = tickers.OrderBy(t => t.AskPrice).First();
		var bestBid = tickers.OrderByDescending(t => t.BidPrice).First();
		if (bestAsk.Exchange == bestBid.Exchange)
		{
			return [];
		}

		var grossSpread = (bestBid.BidPrice - bestAsk.AskPrice) / bestAsk.AskPrice;
		var netSpread = grossSpread
			- _clientMap[bestAsk.Exchange].TakerFeeRate
			- _clientMap[bestBid.Exchange].TakerFeeRate
			- _settings.SlippageRate;
		if (netSpread < _settings.MinNetSpreadRate)
		{
			return [];
		}

		var estimatedNotional = _settings.BaseOrderQuantity * bestAsk.AskPrice;
		if (estimatedNotional > _settings.MaxNotionalPerTrade)
		{
			return [];
		}

		var fundingRates = GetFreshFundingRates(symbol);
		if (fundingRates.TryGetValue(bestBid.Exchange, out var sellFr)
			&& sellFr < -_settings.MaxFundingRateAbsolute)
		{
			return [];
		}

		var fundingDiff = fundingRates.TryGetValue(bestBid.Exchange, out var frSell)
			&& fundingRates.TryGetValue(bestAsk.Exchange, out var frBuy)
			? frSell - frBuy
			: 0m;

		var opportunity = new ArbitrageOpportunity(
			Symbol: symbol,
			BuyExchange: bestAsk.Exchange,
			SellExchange: bestBid.Exchange,
			BuyPrice: bestAsk.AskPrice,
			SellPrice: bestBid.BidPrice,
			NetSpreadRate: netSpread,
			Quantity: _settings.BaseOrderQuantity,
			FundingDiff: fundingDiff,
			Timestamp: DateTimeOffset.UtcNow);

		return ShouldPublish(opportunity) ? [opportunity] : [];
	}

	private List<Ticker> GetFreshTickers(string symbol)
	{
		var now = DateTimeOffset.UtcNow;
		lock (_cacheLock)
		{
			return _tickerCache
				.Where(item => item.Value.Value.Symbol == symbol
					&& now - item.Value.CachedAt <= TimeSpan.FromMilliseconds(_settings.MaxStaleDataMs))
				.Select(item => item.Value.Value)
				.GroupBy(item => item.Exchange)
				.Select(group => group.OrderByDescending(t => t.Timestamp).First())
				.ToList();
		}
	}

	private bool ShouldPublish(ArbitrageOpportunity opportunity)
	{
		var key = $"{opportunity.Symbol}:{opportunity.BuyExchange}:{opportunity.SellExchange}";
		lock (_cacheLock)
		{
			if (_lastPublishedAt.TryGetValue(key, out var lastPublished)
				&& DateTimeOffset.UtcNow - lastPublished <= TimeSpan.FromMilliseconds(_settings.OpportunityPublishCooldownMs))
			{
				return false;
			}

			_lastPublishedAt[key] = DateTimeOffset.UtcNow;
			return true;
		}
	}

	private Dictionary<ExchangeName, decimal> GetFreshFundingRates(string symbol)
	{
		var now = DateTimeOffset.UtcNow;
		lock (_cacheLock)
		{
			return _fundingCache
				.Where(item => item.Value.Value.Symbol == symbol
					//&& now - item.Value.CachedAt <= TimeSpan.FromMilliseconds(_settings.MaxStaleDataMs)
					)
				.ToDictionary(item => item.Value.Value.Exchange, item => item.Value.Value.Rate);
		}
	}

	private static async Task TryRollbackAsync(
		IExchangeClient client, string symbol, OrderSide side, decimal quantity, CancellationToken cancellationToken)
	{
		try
		{
			await client.PlaceOrderAsync(
				new OrderRequest(symbol, side, OrderType.Market, quantity), cancellationToken);
		}
		catch { }
	}

	private static async Task<decimal> GetNetPositionAsync(
		IExchangeClient client, string symbol, CancellationToken cancellationToken)
	{
		try
		{
			var positions = await client.GetPositionsAsync(symbol, cancellationToken);
			return positions.Where(p => p.Symbol == symbol).Sum(p => p.Size);
		}
		catch
		{
			return 0m;
		}
	}

	private static decimal EstimatePnl(
		decimal buyPrice, decimal sellPrice, decimal quantity,
		decimal buyFeeRate, decimal sellFeeRate)
	{
		var gross = (sellPrice - buyPrice) * quantity;
		var fees = buyPrice * quantity * buyFeeRate + sellPrice * quantity * sellFeeRate;
		return gross - fees;
	}

	private WebSocketTickerHub CreateTickerHub(IReadOnlyList<string> symbols)
	{
		return new WebSocketTickerHub(
			enabledExchanges: _clients.Select(c => c.Name),
			symbols: symbols,
			onTicker: OnTickerReceived,
			onFundingRate: OnFundingRateReceived,
			reconnectDelayMs: _settings.WebSocketReconnectDelayMs);
	}

	private void TrimCaches(IReadOnlyCollection<string> trackedSymbols)
	{
		var symbolSet = trackedSymbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
		lock (_cacheLock)
		{
			foreach (var key in _tickerCache.Where(item => !symbolSet.Contains(item.Value.Value.Symbol)).Select(item => item.Key).ToList())
			{
				_tickerCache.Remove(key);
			}

			foreach (var key in _fundingCache.Where(item => !symbolSet.Contains(item.Value.Value.Symbol)).Select(item => item.Key).ToList())
			{
				_fundingCache.Remove(key);
			}

			foreach (var key in _lastPublishedAt.Where(item => !symbolSet.Contains(item.Key.Split(':')[0])).Select(item => item.Key).ToList())
			{
				_lastPublishedAt.Remove(key);
			}
		}
	}

	private static string BuildCacheKey(ExchangeName exchange, string symbol) => $"{exchange}:{symbol}";
}
