using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

public sealed class ExecutionStats
{
	private readonly List<TradeRecord> _trades = [];
	private readonly object _lock = new();

	public int TotalOpportunitiesFound { get; private set; }
	public int TotalExecuted { get; private set; }
	public int TotalFailed { get; private set; }
	public decimal TotalEstimatedPnl { get; private set; }
	public IReadOnlyList<TradeRecord> Trades { get { lock (_lock) { return [.. _trades]; } } }

	public void RecordOpportunity() { lock (_lock) { TotalOpportunitiesFound++; } }

	public void RecordTrade(TradeRecord trade)
	{
		lock (_lock)
		{
			_trades.Add(trade);
			TotalExecuted++;
			TotalEstimatedPnl += trade.EstimatedPnl;
		}
	}

	public void RecordFailure() { lock (_lock) { TotalFailed++; } }
}
