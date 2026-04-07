using System.Globalization;
using System.Text;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

public sealed class BybitPerpClient : IExchangeClient
{
	private readonly HttpClient _httpClient;
	private readonly ExchangeClientOptions _options;
	private readonly Dictionary<string, InstrumentInfo> _instrumentInfoCache = new(StringComparer.OrdinalIgnoreCase);

	public BybitPerpClient(ExchangeClientOptions options)
	{
		_options = options;
		_httpClient = new HttpClient
		{
			BaseAddress = new Uri(options.BaseUrl),
			Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds)
		};
	}

	public ExchangeName Name => ExchangeName.Bybit;
	public decimal TakerFeeRate => _options.TakerFeeRate;
	public string MarginAsset => _options.MarginAsset;

	public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/v5/market/time", cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken cancellationToken = default)
	{
		var result = new List<string>();
		string? cursor = null;

		do
		{
			var path = "/v5/market/instruments-info?category=linear&limit=1000";
			if (!string.IsNullOrWhiteSpace(cursor))
			{
				path += $"&cursor={Uri.EscapeDataString(cursor)}";
			}

			using var response = await _httpClient.GetAsync(path, cancellationToken);
			var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
			var resultNode = json.RootElement.GetProperty("result");
			foreach (var item in resultNode.GetProperty("list").EnumerateArray())
			{
				var symbol = item.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;
				var status = item.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
				var quoteCoin = item.TryGetProperty("quoteCoin", out var quoteEl) ? quoteEl.GetString() : null;

				if (status == "Trading"
					&& quoteCoin == "USDT"
					&& !string.IsNullOrWhiteSpace(symbol))
				{
					result.Add(symbol);
				}
			}

			cursor = resultNode.TryGetProperty("nextPageCursor", out var cursorEl) ? cursorEl.GetString() : null;
		}
		while (!string.IsNullOrWhiteSpace(cursor));

		return result;
	}

	public async Task<IReadOnlyList<SymbolMarketSnapshot>> GetMarketSnapshotsAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/v5/market/tickers?category=linear", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var snapshots = new List<SymbolMarketSnapshot>();
		foreach (var item in json.RootElement.GetProperty("result").GetProperty("list").EnumerateArray())
		{
			var symbol = item.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;
			var turnover = item.TryGetProperty("turnover24h", out var turnoverEl) ? ExchangeClientHelpers.ParseDecimal(turnoverEl) : 0m;
			var lastPrice = item.TryGetProperty("lastPrice", out var priceEl) ? ExchangeClientHelpers.ParseDecimal(priceEl) : 0m;
			var priceChange = item.TryGetProperty("price24hPcnt", out var changeEl) ? ExchangeClientHelpers.ParseDecimal(changeEl) : 0m;

			if (!string.IsNullOrWhiteSpace(symbol) && symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) && turnover > 0m)
			{
				snapshots.Add(new SymbolMarketSnapshot(symbol, Name, lastPrice, turnover, priceChange));
			}
		}

		return snapshots;
	}

	public async Task<Ticker> GetTickerAsync(string symbol, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync($"/v5/market/tickers?category=linear&symbol={symbol}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var list = json.RootElement.GetProperty("result").GetProperty("list");
		if (list.GetArrayLength() == 0)
		{
			throw new ExchangeClientException($"Bybit 行情为空: {symbol}");
		}

		var ticker = list[0];
		var bid = ExchangeClientHelpers.ParseDecimal(ticker.GetProperty("bid1Price"));
		var ask = ExchangeClientHelpers.ParseDecimal(ticker.GetProperty("ask1Price"));
		var mark = ExchangeClientHelpers.ParseDecimal(ticker.GetProperty("markPrice"));
		return new Ticker(symbol, bid, ask, mark, Name, DateTimeOffset.UtcNow);
	}

	public async Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();

		var bodyObject = new Dictionary<string, object?>
		{
			["category"] = "linear",
			["symbol"] = request.Symbol,
			["side"] = request.Side == OrderSide.Buy ? "Buy" : "Sell",
			["orderType"] = request.Type == OrderType.Market ? "Market" : "Limit",
			["qty"] = request.Quantity.ToString(CultureInfo.InvariantCulture)
		};

		if (request.Type == OrderType.Limit && request.Price.HasValue)
		{
			bodyObject["price"] = request.Price.Value.ToString(CultureInfo.InvariantCulture);
		}

		var body = JsonSerializer.Serialize(bodyObject);
		var signedRequest = BuildSignedRequest(HttpMethod.Post, "/v5/order/create", string.Empty, body);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var result = json.RootElement.GetProperty("result");
		var orderId = result.TryGetProperty("orderId", out var orderIdElement) ? orderIdElement.GetString() ?? string.Empty : string.Empty;
		return new OrderResult(orderId, true, request.Quantity, request.Price ?? 0m, "已受理");
	}

	public async Task<decimal> GetAvailableMarginAsync(string asset, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var query = $"accountType=UNIFIED&coin={asset}";
		var signedRequest = BuildSignedRequest(HttpMethod.Get, "/v5/account/wallet-balance", query, string.Empty);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var list = json.RootElement.GetProperty("result").GetProperty("list");
		if (list.GetArrayLength() == 0)
		{
			return 0m;
		}

		var account = list[0];
		if (!account.TryGetProperty("coin", out var coinArray))
		{
			return 0m;
		}

		foreach (var coin in coinArray.EnumerateArray())
		{
			if (!coin.TryGetProperty("coin", out var coinName) || !string.Equals(coinName.GetString(), asset, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (coin.TryGetProperty("availableToWithdraw", out var available))
			{
				return ExchangeClientHelpers.ParseDecimal(available);
			}
		}

		return 0m;
	}

	private HttpRequestMessage BuildSignedRequest(HttpMethod method, string path, string query, string body)
	{
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
		var recvWindow = _options.RecvWindowMs.ToString(CultureInfo.InvariantCulture);
		var payload = string.IsNullOrEmpty(query) ? body : query;
		var prehash = $"{timestamp}{_options.Credentials.ApiKey}{recvWindow}{payload}";
		var signature = ExchangeClientHelpers.SignHexSha256(_options.Credentials.ApiSecret, prehash);

		var uri = string.IsNullOrWhiteSpace(query) ? path : $"{path}?{query}";
		var request = new HttpRequestMessage(method, uri);
		request.Headers.Add("X-BAPI-API-KEY", _options.Credentials.ApiKey);
		request.Headers.Add("X-BAPI-TIMESTAMP", timestamp);
		request.Headers.Add("X-BAPI-RECV-WINDOW", recvWindow);
		request.Headers.Add("X-BAPI-SIGN", signature);

		if (!string.IsNullOrEmpty(body))
		{
			request.Content = new StringContent(body, Encoding.UTF8, "application/json");
		}

		return request;
	}

	public async Task InitializeAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
	{
		var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
		string? cursor = null;

		do
		{
			var path = "/v5/market/instruments-info?category=linear&limit=1000";
			if (!string.IsNullOrWhiteSpace(cursor))
			{
				path += $"&cursor={Uri.EscapeDataString(cursor)}";
			}

			using var response = await _httpClient.GetAsync(path, cancellationToken);
			var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
			var result = json.RootElement.GetProperty("result");
			foreach (var info in result.GetProperty("list").EnumerateArray())
			{
				var symbol = info.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;
				if (string.IsNullOrWhiteSpace(symbol) || !symbolSet.Contains(symbol))
				{
					continue;
				}

				_instrumentInfoCache[symbol] = ParseInstrumentInfo(info, symbol);
			}

			cursor = result.TryGetProperty("nextPageCursor", out var cursorEl) ? cursorEl.GetString() : null;
		}
		while (!string.IsNullOrWhiteSpace(cursor));
	}

	public async Task<IReadOnlyList<Position>> GetPositionsAsync(string? symbol = null, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var query = "category=linear";
		if (!string.IsNullOrEmpty(symbol))
		{
			query += $"&symbol={symbol}";
		}

		var signedRequest = BuildSignedRequest(HttpMethod.Get, "/v5/position/list", query, string.Empty);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var list = json.RootElement.GetProperty("result").GetProperty("list");
		var positions = new List<Position>();
		foreach (var item in list.EnumerateArray())
		{
			var sym = item.TryGetProperty("symbol", out var symEl) ? symEl.GetString() ?? string.Empty : string.Empty;
			var size = item.TryGetProperty("size", out var sizeEl) ? ExchangeClientHelpers.ParseDecimal(sizeEl) : 0m;
			if (size == 0m) continue;
			var side = item.TryGetProperty("side", out var sideEl) ? sideEl.GetString() : "Buy";
			var signedSize = side == "Sell" ? -size : size;
			var avgPrice = item.TryGetProperty("avgPrice", out var priceEl) ? ExchangeClientHelpers.ParseDecimal(priceEl) : 0m;
			var pnl = item.TryGetProperty("unrealisedPnl", out var pnlEl) ? ExchangeClientHelpers.ParseDecimal(pnlEl) : 0m;
			positions.Add(new Position(sym, Name, signedSize, avgPrice, pnl, DateTimeOffset.UtcNow));
		}

		return positions;
	}

	public async Task<bool> CancelOrderAsync(string symbol, string orderId, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var body = JsonSerializer.Serialize(new Dictionary<string, string>
		{
			["category"] = "linear",
			["symbol"] = symbol,
			["orderId"] = orderId
		});
		var signedRequest = BuildSignedRequest(HttpMethod.Post, "/v5/order/cancel", string.Empty, body);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<FundingRate> GetFundingRateAsync(string symbol, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync($"/v5/market/tickers?category=linear&symbol={symbol}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var list = json.RootElement.GetProperty("result").GetProperty("list");
		if (list.GetArrayLength() == 0)
		{
			return new FundingRate(symbol, Name, 0m, DateTimeOffset.UtcNow);
		}

		var ticker = list[0];
		var rate = ticker.TryGetProperty("fundingRate", out var rateEl) ? ExchangeClientHelpers.ParseDecimal(rateEl) : 0m;
		var nextTsStr = ticker.TryGetProperty("nextFundingTime", out var tsEl) ? tsEl.GetString() : null;
		var nextTime = long.TryParse(nextTsStr, out var ts) ? DateTimeOffset.FromUnixTimeMilliseconds(ts) : DateTimeOffset.UtcNow;
		return new FundingRate(symbol, Name, rate, nextTime);
	}

	public async Task<InstrumentInfo> GetInstrumentInfoAsync(string symbol, CancellationToken cancellationToken = default)
	{
		if (_instrumentInfoCache.TryGetValue(symbol, out var cached))
		{
			return cached;
		}

		using var response = await _httpClient.GetAsync($"/v5/market/instruments-info?category=linear&symbol={symbol}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "Bybit");
		var list = json.RootElement.GetProperty("result").GetProperty("list");
		if (list.GetArrayLength() == 0)
		{
			throw new ExchangeClientException($"Bybit 合约信息为空: {symbol}");
		}

		var instrumentInfo = ParseInstrumentInfo(list[0], symbol);
		_instrumentInfoCache[symbol] = instrumentInfo;
		return instrumentInfo;
	}

	private InstrumentInfo ParseInstrumentInfo(JsonElement info, string symbol)
	{
		decimal minQty = 0.001m, stepSize = 0.001m, tickSize = 0.1m;
		if (info.TryGetProperty("lotSizeFilter", out var lotFilter))
		{
			if (lotFilter.TryGetProperty("minOrderQty", out var minEl)) minQty = ExchangeClientHelpers.ParseDecimal(minEl);
			if (lotFilter.TryGetProperty("qtyStep", out var stepEl)) stepSize = ExchangeClientHelpers.ParseDecimal(stepEl);
		}

		if (info.TryGetProperty("priceFilter", out var priceFilter))
		{
			if (priceFilter.TryGetProperty("tickSize", out var tickEl)) tickSize = ExchangeClientHelpers.ParseDecimal(tickEl);
		}

		return new InstrumentInfo(symbol, Name, minQty, stepSize, tickSize, 1m, CountDecimals(stepSize), CountDecimals(tickSize));
	}

	private static int CountDecimals(decimal value)
	{
		var str = value.ToString("G", CultureInfo.InvariantCulture);
		var dotIndex = str.IndexOf('.');
		return dotIndex < 0 ? 0 : str.Length - dotIndex - 1;
	}

	private void EnsureCredentials()
	{
		if (string.IsNullOrWhiteSpace(_options.Credentials.ApiKey) || string.IsNullOrWhiteSpace(_options.Credentials.ApiSecret))
		{
			throw new ExchangeClientException("Bybit 凭证缺失。");
		}
	}
}
