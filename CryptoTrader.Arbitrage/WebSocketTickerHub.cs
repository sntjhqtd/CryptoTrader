using CryptoTrader.Core;
using CryptoTrader.Exchanges;

namespace CryptoTrader.Arbitrage;

internal sealed class WebSocketTickerHub
{
	private readonly List<ExchangeWebSocketClient> _clients = [];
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
			_clients.Add(ExchangeWebSocketClientFactory.Create(exchange, onTicker, onFundingRate, reconnectDelayMs));
		}
	}

	public Task StartAsync()
	{
		if (_cts is not null)
		{
			return Task.CompletedTask;
		}

		_cts = new CancellationTokenSource();
		foreach (var client in _clients)
		{
			_workers.Add(Task.Run(() => client.RunAsync(GetSymbolsSnapshot, _cts.Token), _cts.Token));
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
		foreach (var client in _clients)
		{
			client.Abort();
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

		await Task.WhenAll(_clients.Select(client => client.UpdateSymbolsAsync(added, removed, cancellationToken)));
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
