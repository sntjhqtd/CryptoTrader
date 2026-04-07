using System.Net.WebSockets;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

internal sealed class BinanceWebSocketChannel : ExchangeWebSocketChannel
{
	public BinanceWebSocketChannel(Action<Ticker> onTicker, Action<FundingRate> onFundingRate, int reconnectDelayMs)
		: base(onTicker, onFundingRate, reconnectDelayMs)
	{
	}

	protected override ExchangeName Exchange => ExchangeName.Binance;

	protected override Uri WebSocketUri => new("wss://fstream.binance.com/ws");

	protected override Task SubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken)
	{
		return SendSubscriptionAsync(ws, symbols, "SUBSCRIBE", cancellationToken);
	}

	protected override Task UnsubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken)
	{
		return SendSubscriptionAsync(ws, symbols, "UNSUBSCRIBE", cancellationToken);
	}

	protected override Ticker? ParseTicker(JsonDocument json)
	{
		var data = GetPayloadRoot(json);
		if (!data.TryGetProperty("s", out var symbolEl)
			|| !data.TryGetProperty("b", out var bidEl)
			|| !data.TryGetProperty("a", out var askEl))
		{
			return null;
		}

		var symbol = symbolEl.GetString();
		if (string.IsNullOrWhiteSpace(symbol))
		{
			return null;
		}

		var bid = ParseDecimal(bidEl);
		var ask = ParseDecimal(askEl);
		if (bid <= 0m || ask <= 0m)
		{
			return null;
		}

		var mark = (bid + ask) / 2m;
		return new Ticker(symbol, bid, ask, mark, Exchange, DateTimeOffset.UtcNow);
	}

	protected override FundingRate? ParseFundingRate(JsonDocument json)
	{
		var data = GetPayloadRoot(json);
		if (!data.TryGetProperty("s", out var symbolEl)
			|| !data.TryGetProperty("r", out var rateEl)
			|| !data.TryGetProperty("T", out var nextEl))
		{
			return null;
		}

		var symbol = symbolEl.GetString();
		if (string.IsNullOrWhiteSpace(symbol))
		{
			return null;
		}

		var rate = ParseDecimal(rateEl);
		var nextTime = nextEl.TryGetInt64(out var nextTs)
			? DateTimeOffset.FromUnixTimeMilliseconds(nextTs)
			: DateTimeOffset.UtcNow;
		return new FundingRate(symbol, Exchange, rate, nextTime);
	}

	private Task SendSubscriptionAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, string method, CancellationToken cancellationToken)
	{
		var args = symbols
			.Where(symbol => !string.IsNullOrWhiteSpace(symbol))
			.SelectMany(symbol =>
			{
				var stream = symbol.ToLowerInvariant();
				return new[] { $"{stream}@bookTicker", $"{stream}@markPrice@1s" };
			})
			.ToList();
		if (args.Count == 0)
		{
			return Task.CompletedTask;
		}

		return SendJsonAsync(
			ws,
			JsonSerializer.Serialize(new { method, @params = args, id = Environment.TickCount64 }),
			cancellationToken);
	}
}