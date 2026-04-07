using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

internal sealed class WebSocketTickerHub
{
	private readonly List<ExchangeWebSocketChannel> _channels = [];
	private readonly List<Task> _workers = [];
	private readonly object _symbolsLock = new();
	private HashSet<string> _symbols;
	private CancellationTokenSource? _cts;

	public WebSocketTickerHub(
		IEnumerable<ExchangeName> enabledExchanges,
		IReadOnlyList<string> symbols,
		Action<Ticker> onTicker,
		Action<FundingRate> onFundingRate,
		int reconnectDelayMs)
	{
		_symbols = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);

		foreach (var exchange in enabledExchanges.Distinct())
		{
			switch (exchange)
			{
				case ExchangeName.Binance:
					_channels.Add(new BinanceWebSocketChannel(onTicker, onFundingRate, reconnectDelayMs));
					break;
				case ExchangeName.Bybit:
					_channels.Add(new BybitWebSocketChannel(onTicker, onFundingRate, reconnectDelayMs));
					break;
				case ExchangeName.Okex:
					_channels.Add(new OkxWebSocketChannel(onTicker, onFundingRate, reconnectDelayMs));
					break;
			}
		}
	}

	public Task StartAsync()
	{
		if (_cts is not null)
		{
			return Task.CompletedTask;
		}

		_cts = new CancellationTokenSource();
		foreach (var channel in _channels)
		{
			_workers.Add(Task.Run(() => channel.RunAsync(GetSymbolsSnapshot, _cts.Token), _cts.Token));
		}

		return Task.CompletedTask;
	}

	public async Task StopAsync()
	{
		if (_cts is null)
		{
			return;
		}

		_cts.Cancel();
		foreach (var channel in _channels)
		{
			channel.Abort();
		}
		try
		{
			await Task.WhenAll(_workers);
		}
		catch
		{
			// 忽略关闭过程中的异常
		}
		finally
		{
			_workers.Clear();
			_cts.Dispose();
			_cts = null;
		}
	}

	public async Task<bool> UpdateSymbolsAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
	{
		var normalized = symbols
			.Where(symbol => !string.IsNullOrWhiteSpace(symbol))
			.Select(symbol => symbol.ToUpperInvariant())
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		List<string> added;
		List<string> removed;
		lock (_symbolsLock)
		{
			added = normalized.Except(_symbols, StringComparer.OrdinalIgnoreCase).ToList();
			removed = _symbols.Except(normalized, StringComparer.OrdinalIgnoreCase).ToList();
			if (added.Count == 0 && removed.Count == 0)
			{
				return false;
			}

			_symbols = normalized;
		}

		await Task.WhenAll(_channels.Select(channel => channel.UpdateSymbolsAsync(added, removed, cancellationToken)));
		return true;
	}

	private List<string> GetSymbolsSnapshot()
	{
		lock (_symbolsLock)
		{
			return [.. _symbols];
		}
	}
}
