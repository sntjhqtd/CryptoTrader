using System.Net.WebSockets;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

public sealed class BybitWebSocketClient : ExchangeWebSocketClient
{
	public BybitWebSocketClient(Action<Ticker> onTicker, Action<FundingRate> onFundingRate, int reconnectDelayMs)
		: base(onTicker, onFundingRate, reconnectDelayMs)
	{
	}

	public override ExchangeName Exchange => ExchangeName.Bybit;

	protected override Uri WebSocketUri => new("wss://stream.bybit.com/v5/public/linear");

	protected override Task SubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken)
	{
		return SendSubscriptionAsync(ws, symbols, "subscribe", cancellationToken);
	}

	protected override Task UnsubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken)
	{
		return SendSubscriptionAsync(ws, symbols, "unsubscribe", cancellationToken);
	}

	protected override Ticker? ParseTicker(JsonDocument json)
	{
		if (!json.RootElement.TryGetProperty("topic", out var topicEl))
		{
			return null;
		}

		var topic = topicEl.GetString();
		if (string.IsNullOrWhiteSpace(topic) || !topic.StartsWith("tickers.", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		if (!json.RootElement.TryGetProperty("data", out var data))
		{
			return null;
		}

		var symbol = data.TryGetProperty("symbol", out var symbolEl)
			? symbolEl.GetString()
			: topic["tickers.".Length..];
		if (string.IsNullOrWhiteSpace(symbol))
		{
			return null;
		}

		var bid = data.TryGetProperty("bid1Price", out var bidEl) ? ParseDecimal(bidEl) : 0m;
		var ask = data.TryGetProperty("ask1Price", out var askEl) ? ParseDecimal(askEl) : 0m;
		if (bid <= 0m || ask <= 0m)
		{
			return null;
		}

		var mark = data.TryGetProperty("markPrice", out var markEl) ? ParseDecimal(markEl) : (bid + ask) / 2m;
		return new Ticker(symbol, bid, ask, mark, Exchange, DateTimeOffset.UtcNow);
	}

	protected override FundingRate? ParseFundingRate(JsonDocument json)
	{
		if (!json.RootElement.TryGetProperty("topic", out var topicEl))
		{
			return null;
		}

		var topic = topicEl.GetString();
		if (string.IsNullOrWhiteSpace(topic) || !topic.StartsWith("tickers.", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		if (!json.RootElement.TryGetProperty("data", out var data))
		{
			return null;
		}

		var symbol = data.TryGetProperty("symbol", out var symbolEl)
			? symbolEl.GetString()
			: topic["tickers.".Length..];
		if (string.IsNullOrWhiteSpace(symbol))
		{
			return null;
		}

		if (!data.TryGetProperty("fundingRate", out var rateEl))
		{
			return null;
		}

		var rate = ParseDecimal(rateEl);
		var nextTime = data.TryGetProperty("nextFundingTime", out var nextEl)
			&& long.TryParse(nextEl.GetString(), out var nextTs)
				? DateTimeOffset.FromUnixTimeMilliseconds(nextTs)
				: DateTimeOffset.UtcNow;
		return new FundingRate(symbol, Exchange, rate, nextTime);
	}

	private Task SendSubscriptionAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, string operation, CancellationToken cancellationToken)
	{
		var args = symbols
			.Where(symbol => !string.IsNullOrWhiteSpace(symbol))
			.Select(symbol => $"tickers.{symbol}")
			.ToArray();
		if (args.Length == 0)
		{
			return Task.CompletedTask;
		}

		return SendJsonAsync(
			ws,
			JsonSerializer.Serialize(new { op = operation, args }),
			cancellationToken);
	}
}