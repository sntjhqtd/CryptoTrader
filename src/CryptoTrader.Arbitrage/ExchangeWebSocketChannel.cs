using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Arbitrage;

internal abstract class ExchangeWebSocketChannel
{
	private readonly Action<Ticker> _onTicker;
	private readonly Action<FundingRate> _onFundingRate;
	private readonly int _reconnectDelayMs;
	private readonly SemaphoreSlim _sendLock = new(1, 1);
	private ClientWebSocket? _webSocket;

	protected ExchangeWebSocketChannel(Action<Ticker> onTicker, Action<FundingRate> onFundingRate, int reconnectDelayMs)
	{
		_onTicker = onTicker;
		_onFundingRate = onFundingRate;
		_reconnectDelayMs = Math.Max(1000, reconnectDelayMs);
	}

	protected abstract ExchangeName Exchange { get; }

	protected abstract Uri WebSocketUri { get; }

	public async Task RunAsync(Func<List<string>> getSymbolsSnapshot, CancellationToken cancellationToken)
	{
		while (!cancellationToken.IsCancellationRequested)
		{
			ClientWebSocket? ws = null;
			try
			{
				ws = new ClientWebSocket();
				await ws.ConnectAsync(WebSocketUri, cancellationToken);
				_webSocket = ws;

				var symbols = getSymbolsSnapshot();
				if (symbols.Count > 0)
				{
					await SubscribeAsync(ws, symbols, cancellationToken);
				}

				await ReceiveTextLoopAsync(ws, cancellationToken);
			}
			catch
			{
				// 连接异常后等待重连
			}
			finally
			{
				if (ReferenceEquals(_webSocket, ws))
				{
					_webSocket = null;
				}

				ws?.Dispose();
			}

			if (!cancellationToken.IsCancellationRequested)
			{
				await Task.Delay(_reconnectDelayMs, cancellationToken);
			}
		}
	}

	public async Task UpdateSymbolsAsync(IReadOnlyList<string> added, IReadOnlyList<string> removed, CancellationToken cancellationToken)
	{
		var ws = _webSocket;
		if (ws is null || ws.State != WebSocketState.Open)
		{
			return;
		}

		if (removed.Count > 0)
		{
			await UnsubscribeAsync(ws, removed, cancellationToken);
		}

		if (added.Count > 0)
		{
			await SubscribeAsync(ws, added, cancellationToken);
		}
	}

	public void Abort()
	{
		try
		{
			_webSocket?.Abort();
		}
		catch
		{
		}
	}

	protected abstract Task SubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken);

	protected abstract Task UnsubscribeAsync(ClientWebSocket ws, IReadOnlyList<string> symbols, CancellationToken cancellationToken);

	protected abstract Ticker? ParseTicker(JsonDocument json);

	protected abstract FundingRate? ParseFundingRate(JsonDocument json);

	protected async Task SendJsonAsync(ClientWebSocket ws, string payload, CancellationToken cancellationToken)
	{
		await _sendLock.WaitAsync(cancellationToken);
		try
		{
			if (ws.State != WebSocketState.Open)
			{
				return;
			}

			var bytes = Encoding.UTF8.GetBytes(payload);
			await ws.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
		}
		finally
		{
			_sendLock.Release();
		}
	}

	protected static JsonElement GetPayloadRoot(JsonDocument json)
	{
		return json.RootElement.TryGetProperty("data", out var data) ? data : json.RootElement;
	}

	protected static decimal ParseDecimal(JsonElement element)
	{
		if (element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var numeric))
		{
			return numeric;
		}

		if (element.ValueKind == JsonValueKind.String && decimal.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromString))
		{
			return fromString;
		}

		return 0m;
	}

	protected static string ToOkxInstrumentId(string symbol)
	{
		if (symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase))
		{
			var baseAsset = symbol[..^4].ToUpperInvariant();
			return $"{baseAsset}-USDT-SWAP";
		}

		return symbol;
	}

	protected static string FromOkxInstrumentId(string instrumentId)
	{
		var parts = instrumentId.Split('-');
		return parts.Length >= 2 ? parts[0] + parts[1] : instrumentId;
	}

	private async Task ReceiveTextLoopAsync(ClientWebSocket ws, CancellationToken cancellationToken)
	{
		while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
		{
			var text = await ReadTextMessageAsync(ws, cancellationToken);
			if (string.IsNullOrWhiteSpace(text))
			{
				continue;
			}

			try
			{
				using var json = JsonDocument.Parse(text);
				var fundingRate = ParseFundingRate(json);
				if (fundingRate is not null)
				{
					_onFundingRate(fundingRate with { Exchange = Exchange });
				}

				var ticker = ParseTicker(json);
				if (ticker is not null)
				{
					_onTicker(ticker with { Exchange = Exchange, Timestamp = DateTimeOffset.UtcNow });
				}
			}
			catch
			{
				// 忽略非行情消息
			}
		}
	}

	private static async Task<string?> ReadTextMessageAsync(ClientWebSocket ws, CancellationToken cancellationToken)
	{
		var buffer = new byte[8192];
		using var ms = new MemoryStream();

		while (true)
		{
			var result = await ws.ReceiveAsync(buffer, cancellationToken);
			if (result.MessageType == WebSocketMessageType.Close)
			{
				return null;
			}

			if (result.MessageType != WebSocketMessageType.Text)
			{
				if (result.EndOfMessage)
				{
					return null;
				}
				continue;
			}

			ms.Write(buffer, 0, result.Count);
			if (result.EndOfMessage)
			{
				return Encoding.UTF8.GetString(ms.ToArray());
			}
		}
	}
}