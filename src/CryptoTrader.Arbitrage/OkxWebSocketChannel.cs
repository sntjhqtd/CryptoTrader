using System.Net.WebSockets;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

internal sealed class OkxWebSocketChannel : ExchangeWebSocketChannel
{
	public OkxWebSocketChannel(Action<Ticker> onTicker, Action<FundingRate> onFundingRate, int reconnectDelayMs)
		: base(onTicker, onFundingRate, reconnectDelayMs)
	{
	}

	protected override ExchangeName Exchange => ExchangeName.Okex;

	protected override Uri WebSocketUri => new("wss://ws.okx.com:8443/ws/v5/public");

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
		if (json.RootElement.TryGetProperty("arg", out var channelArg)
			&& channelArg.TryGetProperty("channel", out var channelEl)
			&& channelEl.GetString() != "tickers")
		{
			return null;
		}

		if (!json.RootElement.TryGetProperty("arg", out var arg)
			|| !arg.TryGetProperty("instId", out var instEl)
			|| !json.RootElement.TryGetProperty("data", out var data)
			|| data.ValueKind != JsonValueKind.Array
			|| data.GetArrayLength() == 0)
		{
			return null;
		}

		var instId = instEl.GetString();
		if (string.IsNullOrWhiteSpace(instId))
		{
			return null;
		}

		var symbol = FromOkxInstrumentId(instId);
		var item = data[0];
		var bid = item.TryGetProperty("bidPx", out var bidEl) ? ParseDecimal(bidEl) : 0m;
		var ask = item.TryGetProperty("askPx", out var askEl) ? ParseDecimal(askEl) : 0m;
		if (bid <= 0m || ask <= 0m)
		{
			return null;
		}

		var mark = item.TryGetProperty("last", out var lastEl) ? ParseDecimal(lastEl) : (bid + ask) / 2m;
		return new Ticker(symbol, bid, ask, mark, Exchange, DateTimeOffset.UtcNow);
	}

	protected override FundingRate? ParseFundingRate(JsonDocument json)
	{
		if (!json.RootElement.TryGetProperty("arg", out var arg)
			|| !arg.TryGetProperty("channel", out var channelEl)
			|| channelEl.GetString() != "funding-rate"
			|| !arg.TryGetProperty("instId", out var instEl)
			|| !json.RootElement.TryGetProperty("data", out var data)
			|| data.ValueKind != JsonValueKind.Array
			|| data.GetArrayLength() == 0)
		{
			return null;
		}

		var instId = instEl.GetString();
		if (string.IsNullOrWhiteSpace(instId))
		{
			return null;
		}

		var item = data[0];
		var rate = item.TryGetProperty("fundingRate", out var rateEl) ? ParseDecimal(rateEl) : 0m;
		var nextTime = item.TryGetProperty("nextFundingTime", out var nextEl)
			&& long.TryParse(nextEl.GetString(), out var nextTs)
				? DateTimeOffset.FromUnixTimeMilliseconds(nextTs)
				: DateTimeOffset.UtcNow;
		return new FundingRate(FromOkxInstrumentId(instId), Exchange, rate, nextTime);
	}

	private Task SendSubscriptionAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, string operation, CancellationToken cancellationToken)
	{
		var args = symbols
			.Where(symbol => !string.IsNullOrWhiteSpace(symbol))
			.SelectMany(symbol => new object[]
			{
				new { channel = "tickers", instId = ToOkxInstrumentId(symbol) },
				new { channel = "funding-rate", instId = ToOkxInstrumentId(symbol) }
			})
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