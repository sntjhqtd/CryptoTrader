using CryptoTrader.Arbitrage;
using CryptoTrader.Core;
using Spectre.Console;

namespace CryptoTrader.App;

public sealed class ConsoleDashboard
{
	private readonly object _lock = new();
	private readonly List<string> _messages = [];
	private readonly List<ArbitrageOpportunity> _recentOpportunities = [];
	private readonly List<TradeRecord> _recentTrades = [];
	private readonly Dictionary<string, string> _exchangeStatuses = new(StringComparer.OrdinalIgnoreCase);
	private string _status = "启动中";
	private int _trackedSymbolsCount;
	private decimal _minSpreadRate;
	private string _mode = "模拟";
	private ExecutionStatsSnapshot _stats = new(0, 0, 0, 0m);
	private bool _running;

	public void SetStartupInfo(int trackedSymbolsCount, decimal minSpreadRate, bool dryRun)
	{
		lock (_lock)
		{
			_trackedSymbolsCount = trackedSymbolsCount;
			_minSpreadRate = minSpreadRate;
			_mode = dryRun ? "模拟" : "实盘";
		}
	}

	public void SetExchangeStatus(string exchange, string status)
	{
		lock (_lock)
		{
			_exchangeStatuses[exchange] = status;
		}
	}

	public void SetStatus(string status)
	{
		lock (_lock)
		{
			_status = status;
		}
	}

	public void SetTrackedSymbolsCount(int count)
	{
		lock (_lock)
		{
			_trackedSymbolsCount = count;
		}
	}

	public void UpdateStats(ExecutionStats stats)
	{
		lock (_lock)
		{
			_stats = new ExecutionStatsSnapshot(
				stats.TotalOpportunitiesFound,
				stats.TotalExecuted,
				stats.TotalFailed,
				stats.TotalEstimatedPnl);
		}
	}

	public void AddMessage(string message)
	{
		lock (_lock)
		{
			_messages.Insert(0, $"[{DateTimeOffset.Now:HH:mm:ss}] {message}");
			if (_messages.Count > 10)
			{
				_messages.RemoveAt(_messages.Count - 1);
			}
		}
	}

	public void RecordOpportunity(ArbitrageOpportunity opportunity)
	{
		lock (_lock)
		{
			_recentOpportunities.RemoveAll(item =>
				item.Symbol == opportunity.Symbol
				&& item.BuyExchange == opportunity.BuyExchange
				&& item.SellExchange == opportunity.SellExchange);
			_recentOpportunities.Add(opportunity);
			var sorted = _recentOpportunities
				.OrderByDescending(item => item.NetSpreadRate)
				.ThenByDescending(item => item.Timestamp)
				.Take(12)
				.ToList();
			_recentOpportunities.Clear();
			_recentOpportunities.AddRange(sorted);
		}
	}

	public void RecordTrade(TradeRecord trade)
	{
		lock (_lock)
		{
			_recentTrades.Insert(0, trade);
			if (_recentTrades.Count > 8)
			{
				_recentTrades.RemoveAt(_recentTrades.Count - 1);
			}
		}
	}

	public async Task RunAsync(Func<Task> workflow, CancellationToken cancellationToken)
	{
		_running = true;
		await AnsiConsole.Live(BuildView())
			.AutoClear(false)
			.Overflow(VerticalOverflow.Crop)
			.Cropping(VerticalOverflowCropping.Top)
			.StartAsync(async ctx =>
			{
				var renderTask = Task.Run(async () =>
				{
					while (_running && !cancellationToken.IsCancellationRequested)
					{
						ctx.UpdateTarget(BuildView());
						ctx.Refresh();
						await Task.Delay(250, cancellationToken);
					}
				}, cancellationToken);

				try
				{
					await workflow();
				}
				finally
				{
					_running = false;
					try
					{
						await renderTask;
					}
					catch (OperationCanceledException)
					{
					}

					ctx.UpdateTarget(BuildView());
					ctx.Refresh();
				}
			});
	}

	private Spectre.Console.Rendering.IRenderable BuildView()
	{
		lock (_lock)
		{
			var header = new Grid();
			header.AddColumn(new GridColumn().NoWrap());
			header.AddColumn();
			header.AddRow("[grey]系统[/]", "[bold yellow]CryptoTrader[/]");
			header.AddRow("[grey]状态[/]", GetStatusMarkup(_status));
			header.AddRow("[grey]模式[/]", Markup.Escape(_mode));
			header.AddRow("[grey]币种[/]", $"[deepskyblue1]{_trackedSymbolsCount}[/]");
			header.AddRow("[grey]净价差[/]", $"[aqua]{_minSpreadRate:P2}[/]");
			header.AddRow("[grey]时间[/]", $"[grey]{DateTimeOffset.Now:MM-dd HH:mm:ss}[/]");

			var statusGrid = new Grid();
			statusGrid.AddColumn(new GridColumn().NoWrap());
			statusGrid.AddColumn();
			foreach (var item in _exchangeStatuses.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
			{
				statusGrid.AddRow($"[grey]{Markup.Escape(item.Key)}[/]", GetStatusMarkup(item.Value));
			}
			if (_exchangeStatuses.Count == 0)
			{
				statusGrid.AddRow("[grey]交易所[/]", "[grey]未设置[/]");
			}

			var statsTable = new Table().Border(TableBorder.Rounded).Title("[bold]统计[/]");
			statsTable.AddColumn("发现机会");
			statsTable.AddColumn("已执行");
			statsTable.AddColumn("失败");
			statsTable.AddColumn("累计盈亏");
			statsTable.AddRow(
				_stats.TotalOpportunitiesFound.ToString(),
				_stats.TotalExecuted.ToString(),
				_stats.TotalFailed.ToString(),
				$"{_stats.TotalEstimatedPnl:+0.0000;-0.0000} USDT");

			var opportunitiesTable = new Table().Border(TableBorder.Rounded).Title("[bold]最近机会[/]");
			opportunitiesTable.AddColumn("时间");
			opportunitiesTable.AddColumn("合约");
			opportunitiesTable.AddColumn("买入交易所");
			opportunitiesTable.AddColumn("买入价格");
			opportunitiesTable.AddColumn("卖出交易所");
			opportunitiesTable.AddColumn("卖出价格");
			opportunitiesTable.AddColumn("净价差");
			opportunitiesTable.AddColumn("资金费差");
			foreach (var item in _recentOpportunities
				.OrderByDescending(item => item.NetSpreadRate)
				.ThenByDescending(item => item.Timestamp))
			{
				opportunitiesTable.AddRow(
					item.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
					item.Symbol,
					item.BuyExchange.ToString(),
					item.BuyPrice.ToString("0.########"),
					item.SellExchange.ToString(),
					item.SellPrice.ToString("0.########"),
					GetSpreadMarkup(item.NetSpreadRate),
					GetFundingMarkup(item.FundingDiff));
			}
			if (_recentOpportunities.Count == 0)
			{
				opportunitiesTable.AddRow("-", "-", "-", "-", "-", "-", "-", "-");
			}

			var tradesTable = new Table().Border(TableBorder.Rounded).Title("[bold]最近执行[/]");
			tradesTable.AddColumn("时间");
			tradesTable.AddColumn("合约");
			tradesTable.AddColumn("方向");
			tradesTable.AddColumn("数量");
			tradesTable.AddColumn("预估盈亏");
			foreach (var item in _recentTrades)
			{
				tradesTable.AddRow(
					item.ExecutedAt.ToLocalTime().ToString("HH:mm:ss"),
					item.Symbol,
					$"{item.BuyExchange}->{item.SellExchange}",
					item.Quantity.ToString(),
					GetPnlMarkup(item.EstimatedPnl));
			}
			if (_recentTrades.Count == 0)
			{
				tradesTable.AddRow("-", "-", "-", "-", "-");
			}

			var logTable = new Table().Border(TableBorder.Rounded).Title("[bold]系统消息[/]");
			logTable.AddColumn("消息");
			foreach (var message in _messages)
			{
				logTable.AddRow(Markup.Escape(message));
			}
			if (_messages.Count == 0)
			{
				logTable.AddRow("暂无消息");
			}

			return new Rows(
				new Columns(
					new Panel(header).Header("[bold]运行面板[/]").Expand(),
					new Panel(statusGrid).Header("[bold]连接概览[/]").Expand()),
				new Columns(statsTable, tradesTable),
				opportunitiesTable,
				logTable);
		}
	}

	private static string GetSpreadMarkup(decimal spread)
	{
		var color = spread >= 0.005m ? "lime" : spread >= 0.002m ? "yellow" : "grey";
		return $"[{color}]{spread:P3}[/]";
	}

	private static string GetFundingMarkup(decimal fundingDiff)
	{
		var color = fundingDiff > 0m ? "aqua" : fundingDiff < 0m ? "orange3" : "grey";
		return $"[{color}]{fundingDiff:+0.0000%;-0.0000%}[/]";
	}

	private static string GetPnlMarkup(decimal pnl)
	{
		var color = pnl > 0m ? "lime" : pnl < 0m ? "red" : "grey";
		return $"[{color}]{pnl:+0.0000;-0.0000} USDT[/]";
	}

	private static string GetStatusMarkup(string status)
	{
		return status switch
		{
			"运行中" => "[lime]运行中[/]",
			"已停止" => "[grey]已停止[/]",
			"健康" => "[lime]健康[/]",
			"初始化完成" => "[lime]初始化完成[/]",
			"初始化失败" => "[red]初始化失败[/]",
			"降级模式" => "[yellow]降级模式[/]",
			_ when status.Contains("失败", StringComparison.OrdinalIgnoreCase) => $"[red]{Markup.Escape(status)}[/]",
			_ when status.Contains("重试", StringComparison.OrdinalIgnoreCase) => $"[yellow]{Markup.Escape(status)}[/]",
			_ => $"[deepskyblue1]{Markup.Escape(status)}[/]"
		};
	}

	private sealed record ExecutionStatsSnapshot(
		int TotalOpportunitiesFound,
		int TotalExecuted,
		int TotalFailed,
		decimal TotalEstimatedPnl);
}
