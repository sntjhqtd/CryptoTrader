using CryptoTrader.Arbitrage;
using CryptoTrader.App;
using CryptoTrader.Core;
using CryptoTrader.Exchanges;

var dashboard = new ConsoleDashboard();
var config = AppConfigLoader.Load();
var settings = config.Arbitrage;

IReadOnlyList<IExchangeClient> clients =
[
	.. BuildExchangeClients(config.Exchanges)
];

if (clients.Count < 2)
{
	dashboard.AddMessage("至少需要启用两个交易所。");
	await dashboard.RunAsync(() => Task.CompletedTask, CancellationToken.None);
	return;
}

foreach (var client in clients)
{
	dashboard.SetExchangeStatus(client.Name.ToString(), "已启用");
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
	eventArgs.Cancel = true;
	cts.Cancel();
};

await dashboard.RunAsync(async () =>
{
	dashboard.SetStatus("正在发现合约池");
	var resolvedSymbols = await ResolveTrackedSymbolsAsync(clients, settings, dashboard, CancellationToken.None);
	settings = settings.WithSymbols(resolvedSymbols);
	dashboard.SetStartupInfo(settings.Symbols.Count, settings.MinNetSpreadRate, settings.DryRun);
	dashboard.SetTrackedSymbolsCount(settings.Symbols.Count);

	var engine = new ArbitrageEngine(clients, settings);
	var healthy = await WarmupHealthCheckAsync(engine, dashboard, retries: 3, retryDelayMs: 1500, cts: CancellationToken.None);
	if (!healthy)
	{
		dashboard.AddMessage("交易所连通性检查失败，将以降级模式继续运行。");
		foreach (var client in clients)
		{
			dashboard.SetExchangeStatus(client.Name.ToString(), "降级模式");
		}
	}
	else
	{
		foreach (var client in clients)
		{
			dashboard.SetExchangeStatus(client.Name.ToString(), "健康");
		}
	}

	dashboard.SetStatus("正在初始化合约信息");
	foreach (var client in clients)
	{
		try
		{
			await client.InitializeAsync(settings.Symbols, CancellationToken.None);
			dashboard.AddMessage($"{client.Name}: 合约初始化完成（{settings.Symbols.Count} 个交易对）");
			dashboard.SetExchangeStatus(client.Name.ToString(), "初始化完成");
		}
		catch (Exception ex)
		{
			dashboard.AddMessage($"{client.Name}: 合约初始化失败（{ex.Message}）");
			dashboard.SetExchangeStatus(client.Name.ToString(), "初始化失败");
		}
	}

	await engine.StartAsync();

	var refreshSymbolsTask = settings.AutoRefreshTrackedSymbols
		? RunSymbolRefreshLoopAsync(engine, clients, settings, dashboard, cts.Token)
		: Task.CompletedTask;

	dashboard.SetStatus("运行中");
	dashboard.AddMessage("CryptoTrader 已启动，按 Ctrl+C 停止。");

	try
	{
		while (!cts.IsCancellationRequested)
		{
			try
			{
				var opportunity = await engine.WaitForOpportunityAsync(cts.Token);
				dashboard.RecordOpportunity(opportunity);
				dashboard.UpdateStats(engine.Stats);

				if (settings.AutoExecute && !settings.DryRun)
				{
					try
					{
						var trade = await engine.ExecuteOpportunityAsync(opportunity, cts.Token);
						dashboard.RecordTrade(trade);
						dashboard.AddMessage($"执行成功：{trade.Symbol}，预估盈亏 {trade.EstimatedPnl:+0.0000;-0.0000} USDT");
						dashboard.UpdateStats(engine.Stats);
					}
					catch (Exception exception)
					{
						dashboard.AddMessage($"执行失败：{exception.Message}");
					}
				}
				else
				{
					dashboard.AddMessage($"发现机会：{opportunity.Symbol} {opportunity.BuyExchange}@{opportunity.BuyPrice} -> {opportunity.SellExchange}@{opportunity.SellPrice} ，模拟模式未下单。");
				}
			}
			catch (OperationCanceledException) when (cts.IsCancellationRequested)
			{
				break;
			}
			catch (Exception exception)
			{
				dashboard.AddMessage($"扫描错误：{exception.Message}");
			}
		}
	}
	finally
	{
		cts.Cancel();

		try
		{
			await refreshSymbolsTask;
		}
		catch (OperationCanceledException)
		{
		}

		await engine.StopAsync();
		dashboard.SetStatus("已停止");
	}
}, cts.Token);

static async Task<bool> WarmupHealthCheckAsync(ArbitrageEngine engine, ConsoleDashboard dashboard, int retries, int retryDelayMs, CancellationToken cts)
{
	for (var attempt = 1; attempt <= retries; attempt++)
	{
		if (await engine.HealthCheckAsync(cts))
		{
			return true;
		}

		if (attempt < retries)
		{
			dashboard.AddMessage($"启动健康检查重试 {attempt}/{retries}");
			await Task.Delay(retryDelayMs, cts);
		}
	}

	return false;
}

static IReadOnlyList<IExchangeClient> BuildExchangeClients(ExchangesOptions exchanges)
{
	var clients = new List<IExchangeClient>();

	if (exchanges.Binance.Enabled)
	{
		clients.Add(new BinancePerpClient(exchanges.Binance));
	}

	if (exchanges.Bybit.Enabled)
	{
		clients.Add(new BybitPerpClient(exchanges.Bybit));
	}

	if (exchanges.Okex.Enabled)
	{
		clients.Add(new OkexPerpClient(exchanges.Okex));
	}

	return clients;
}

static async Task<IReadOnlyList<string>> ResolveTrackedSymbolsAsync(
	IReadOnlyList<IExchangeClient> clients,
	ArbitrageSettings settings,
	ConsoleDashboard dashboard,
	CancellationToken cancellationToken)
{
	if (!settings.AutoDiscoverSymbols)
	{
		return settings.Symbols;
	}

	var symbolSets = new List<HashSet<string>>();
	var marketSnapshots = new List<SymbolMarketSnapshot>();
	foreach (var client in clients)
	{
		try
		{
			var symbols = await client.GetTradableSymbolsAsync(cancellationToken);
			var snapshots = await client.GetMarketSnapshotsAsync(cancellationToken);
			symbolSets.Add(symbols.ToHashSet(StringComparer.OrdinalIgnoreCase));
			marketSnapshots.AddRange(snapshots);
			dashboard.AddMessage($"{client.Name}: 发现 {symbols.Count} 个可交易合约");
		}
		catch (Exception exception)
		{
			dashboard.AddMessage($"{client.Name}: 自动发现合约失败（{exception.Message}）");
		}
	}

	if (symbolSets.Count == 0)
	{
		dashboard.AddMessage("自动发现失败，回退到配置文件中的固定交易对。");
		return settings.Symbols;
	}

	var excluded = settings.ExcludedSymbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
	var eligibleSymbols = symbolSets
		.SelectMany(set => set)
		.GroupBy(symbol => symbol, StringComparer.OrdinalIgnoreCase)
		.Where(group => group.Count() >= settings.MinSymbolExchangeCount)
		.Select(group => group.Key)
		.Where(symbol => symbol.EndsWith(settings.QuoteAsset, StringComparison.OrdinalIgnoreCase))
		.Where(symbol => !excluded.Contains(symbol))
		.ToList();

	var ranked = marketSnapshots
		.Where(snapshot => eligibleSymbols.Contains(snapshot.Symbol, StringComparer.OrdinalIgnoreCase))
		.GroupBy(snapshot => snapshot.Symbol, StringComparer.OrdinalIgnoreCase)
		.Select(group => new
		{
			Symbol = group.Key,
			Coverage = group.Select(x => x.Exchange).Distinct().Count(),
			AverageQuoteVolume = group.Average(x => x.QuoteVolume24h),
			MinimumQuoteVolume = group.Min(x => x.QuoteVolume24h),
			AverageAbsoluteChange = group.Average(x => Math.Abs(x.PriceChangePercent24h))
		})
		.Where(item => item.Coverage >= settings.MinSymbolExchangeCount)
		.Where(item => item.MinimumQuoteVolume >= settings.Min24hQuoteVolume)
		.OrderByDescending(item => item.AverageQuoteVolume)
		.ToList();

	var rankedAfterExclusion = ranked
		.Skip(Math.Min(settings.ExcludeTopLiquidityCount, Math.Max(0, ranked.Count - 1)))
		.ToList();

	var discovered = rankedAfterExclusion
		.OrderByDescending(item => item.Coverage)
		.ThenByDescending(item => item.AverageAbsoluteChange)
		.ThenByDescending(item => item.AverageQuoteVolume)
		.Take(settings.MaxTrackedSymbols)
		.Select(item => item.Symbol)
		.ToList();

	if (discovered.Count == 0)
	{
		dashboard.AddMessage("未发现满足条件的共享合约，回退到配置文件中的固定交易对。");
		return settings.Symbols;
	}

	dashboard.AddMessage($"自动发现完成，最终跟踪 {discovered.Count} 个合约。");
	return discovered;
}

static async Task RunSymbolRefreshLoopAsync(
	ArbitrageEngine engine,
	IReadOnlyList<IExchangeClient> clients,
	ArbitrageSettings settings,
	ConsoleDashboard dashboard,
	CancellationToken cancellationToken)
{
	using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, settings.SymbolRefreshIntervalMinutes)));
	while (await timer.WaitForNextTickAsync(cancellationToken))
	{
		var symbols = await ResolveTrackedSymbolsAsync(clients, settings, dashboard, cancellationToken);
		if (await engine.UpdateTrackedSymbolsAsync(symbols, cancellationToken))
		{
			dashboard.SetTrackedSymbolsCount(symbols.Count);
			dashboard.AddMessage($"动态更新监控合约完成，当前跟踪 {symbols.Count} 个币种。");
		}
	}
}

