using System.Globalization;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

public sealed class BinancePerpClient : IExchangeClient
{
	private readonly HttpClient _httpClient;
	private readonly ExchangeClientOptions _options;
	private readonly Dictionary<string, InstrumentInfo> _instrumentInfoCache = new(StringComparer.OrdinalIgnoreCase);

	public BinancePerpClient(ExchangeClientOptions options)
	{
		_options = options;
		_httpClient = BuildHttpClient(options.BaseUrl, options.TimeoutSeconds);
	}

	public ExchangeName Name => ExchangeName.Binance;
	public decimal TakerFeeRate => _options.TakerFeeRate;
	public string MarginAsset => _options.MarginAsset;

	public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/fapi/v1/ping", cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/fapi/v1/exchangeInfo", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var result = new List<string>();
		foreach (var item in json.RootElement.GetProperty("symbols").EnumerateArray())
		{
			var contractType = item.TryGetProperty("contractType", out var ctEl) ? ctEl.GetString() : null;
			var status = item.TryGetProperty("status", out var statusEl) ? statusEl.GetString() : null;
			var quoteAsset = item.TryGetProperty("quoteAsset", out var quoteEl) ? quoteEl.GetString() : null;
			var symbol = item.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;

			if (contractType == "PERPETUAL"
				&& status == "TRADING"
				&& quoteAsset == "USDT"
				&& !string.IsNullOrWhiteSpace(symbol))
			{
				result.Add(symbol);
			}
		}

		return result;
	}

	public async Task<IReadOnlyList<SymbolMarketSnapshot>> GetMarketSnapshotsAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/fapi/v1/ticker/24hr", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var snapshots = new List<SymbolMarketSnapshot>();
		foreach (var item in json.RootElement.EnumerateArray())
		{
			var symbol = item.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;
			var quoteVolume = item.TryGetProperty("quoteVolume", out var volumeEl) ? ExchangeClientHelpers.ParseDecimal(volumeEl) : 0m;
			var lastPrice = item.TryGetProperty("lastPrice", out var priceEl) ? ExchangeClientHelpers.ParseDecimal(priceEl) : 0m;
			var changePercent = item.TryGetProperty("priceChangePercent", out var changeEl) ? ExchangeClientHelpers.ParseDecimal(changeEl) / 100m : 0m;

			if (!string.IsNullOrWhiteSpace(symbol) && symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) && quoteVolume > 0m)
			{
				snapshots.Add(new SymbolMarketSnapshot(symbol, Name, lastPrice, quoteVolume, changePercent));
			}
		}

		return snapshots;
	}

	public async Task<Ticker> GetTickerAsync(string symbol, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync($"/fapi/v1/ticker/bookTicker?symbol={symbol}", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var bid = ExchangeClientHelpers.ParseDecimal(json.RootElement.GetProperty("bidPrice"));
		var ask = ExchangeClientHelpers.ParseDecimal(json.RootElement.GetProperty("askPrice"));
		var mark = (bid + ask) / 2m;

		return new Ticker(symbol, bid, ask, mark, Name, DateTimeOffset.UtcNow);
	}

	public async Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
		var query = new Dictionary<string, string>
		{
			["symbol"] = request.Symbol,
			["side"] = request.Side == OrderSide.Buy ? "BUY" : "SELL",
			["type"] = request.Type == OrderType.Market ? "MARKET" : "LIMIT",
			["quantity"] = request.Quantity.ToString(CultureInfo.InvariantCulture),
			["recvWindow"] = _options.RecvWindowMs.ToString(CultureInfo.InvariantCulture),
			["timestamp"] = timestamp
		};

		if (request.Type == OrderType.Limit && request.Price.HasValue)
		{
			query["price"] = request.Price.Value.ToString(CultureInfo.InvariantCulture);
			query["timeInForce"] = "GTC";
		}

		var queryString = BuildQueryString(query);
		var signature = ExchangeClientHelpers.SignHexSha256(_options.Credentials.ApiSecret, queryString);
		var finalQuery = $"{queryString}&signature={signature}";

		using var message = new HttpRequestMessage(HttpMethod.Post, $"/fapi/v1/order?{finalQuery}");
		message.Headers.Add("X-MBX-APIKEY", _options.Credentials.ApiKey);
		using var response = await _httpClient.SendAsync(message, cancellationToken);
		var json = await ReadAsJsonAsync(response);

		var orderId = json.RootElement.TryGetProperty("orderId", out var orderIdElement)
			? orderIdElement.GetRawText().Trim('"')
			: string.Empty;
		var executedQty = json.RootElement.TryGetProperty("executedQty", out var qtyElement)
			? ExchangeClientHelpers.ParseDecimal(qtyElement)
			: request.Quantity;
		var avgPrice = json.RootElement.TryGetProperty("avgPrice", out var avgElement)
			? ExchangeClientHelpers.ParseDecimal(avgElement)
			: request.Price ?? 0m;

		return new OrderResult(orderId, true, executedQty, avgPrice, "已成交或已受理");
	}

	public async Task<decimal> GetAvailableMarginAsync(string asset, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
		var query = BuildQueryString(new Dictionary<string, string>
		{
			["recvWindow"] = _options.RecvWindowMs.ToString(CultureInfo.InvariantCulture),
			["timestamp"] = timestamp
		});
		var signature = ExchangeClientHelpers.SignHexSha256(_options.Credentials.ApiSecret, query);

		using var request = new HttpRequestMessage(HttpMethod.Get, $"/fapi/v2/balance?{query}&signature={signature}");
		request.Headers.Add("X-MBX-APIKEY", _options.Credentials.ApiKey);
		using var response = await _httpClient.SendAsync(request, cancellationToken);
		var json = await ReadAsJsonAsync(response);

		foreach (var item in json.RootElement.EnumerateArray())
		{
			if (!item.TryGetProperty("asset", out var assetElement) || !string.Equals(assetElement.GetString(), asset, StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (item.TryGetProperty("availableBalance", out var avail))
			{
				return ExchangeClientHelpers.ParseDecimal(avail);
			}
		}

		return 0m;
	}

	public async Task InitializeAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/fapi/v1/exchangeInfo", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var item in json.RootElement.GetProperty("symbols").EnumerateArray())
		{
			var symbol = item.TryGetProperty("symbol", out var symbolEl) ? symbolEl.GetString() : null;
			if (string.IsNullOrWhiteSpace(symbol) || !symbolSet.Contains(symbol))
			{
				continue;
			}

			var instrumentInfo = ParseInstrumentInfo(item, symbol);
			_instrumentInfoCache[symbol] = instrumentInfo;
		}
	}

	public async Task<IReadOnlyList<Position>> GetPositionsAsync(string? symbol = null, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
		var parameters = new Dictionary<string, string>
		{
			["recvWindow"] = _options.RecvWindowMs.ToString(CultureInfo.InvariantCulture),
			["timestamp"] = timestamp
		};
		if (!string.IsNullOrEmpty(symbol))
		{
			parameters["symbol"] = symbol;
		}

		var query = BuildQueryString(parameters);
		var signature = ExchangeClientHelpers.SignHexSha256(_options.Credentials.ApiSecret, query);
		using var request = new HttpRequestMessage(HttpMethod.Get, $"/fapi/v2/positionRisk?{query}&signature={signature}");
		request.Headers.Add("X-MBX-APIKEY", _options.Credentials.ApiKey);
		using var response = await _httpClient.SendAsync(request, cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var positions = new List<Position>();
		foreach (var item in json.RootElement.EnumerateArray())
		{
			var sym = item.TryGetProperty("symbol", out var symEl) ? symEl.GetString() ?? string.Empty : string.Empty;
			var amt = item.TryGetProperty("positionAmt", out var amtEl) ? ExchangeClientHelpers.ParseDecimal(amtEl) : 0m;
			if (amt == 0m) continue;
			var entryPrice = item.TryGetProperty("entryPrice", out var epEl) ? ExchangeClientHelpers.ParseDecimal(epEl) : 0m;
			var pnl = item.TryGetProperty("unRealizedProfit", out var pnlEl) ? ExchangeClientHelpers.ParseDecimal(pnlEl) : 0m;
			positions.Add(new Position(sym, Name, amt, entryPrice, pnl, DateTimeOffset.UtcNow));
		}

		return positions;
	}

	public async Task<bool> CancelOrderAsync(string symbol, string orderId, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
		var query = BuildQueryString(new Dictionary<string, string>
		{
			["symbol"] = symbol,
			["orderId"] = orderId,
			["recvWindow"] = _options.RecvWindowMs.ToString(CultureInfo.InvariantCulture),
			["timestamp"] = timestamp
		});
		var signature = ExchangeClientHelpers.SignHexSha256(_options.Credentials.ApiSecret, query);
		using var request = new HttpRequestMessage(HttpMethod.Delete, $"/fapi/v1/order?{query}&signature={signature}");
		request.Headers.Add("X-MBX-APIKEY", _options.Credentials.ApiKey);
		using var response = await _httpClient.SendAsync(request, cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<FundingRate> GetFundingRateAsync(string symbol, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync($"/fapi/v1/premiumIndex?symbol={symbol}", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var rate = json.RootElement.TryGetProperty("lastFundingRate", out var rateEl) ? ExchangeClientHelpers.ParseDecimal(rateEl) : 0m;
		var nextTs = json.RootElement.TryGetProperty("nextFundingTime", out var tsEl) ? tsEl.GetInt64() : 0L;
		return new FundingRate(symbol, Name, rate, DateTimeOffset.FromUnixTimeMilliseconds(nextTs));
	}

	public async Task<InstrumentInfo> GetInstrumentInfoAsync(string symbol, CancellationToken cancellationToken = default)
	{
		if (_instrumentInfoCache.TryGetValue(symbol, out var cached))
		{
			return cached;
		}

		using var response = await _httpClient.GetAsync($"/fapi/v1/exchangeInfo?symbol={symbol}", cancellationToken);
		var json = await ReadAsJsonAsync(response);
		var symbolsElement = json.RootElement.GetProperty("symbols");
		if (symbolsElement.GetArrayLength() == 0)
		{
			throw new ExchangeClientException($"Binance 合约信息为空: {symbol}");
		}

		var instrumentInfo = ParseInstrumentInfo(symbolsElement[0], symbol);
		_instrumentInfoCache[symbol] = instrumentInfo;
		return instrumentInfo;
	}

	private InstrumentInfo ParseInstrumentInfo(JsonElement info, string symbol)
	{
		var filters = info.GetProperty("filters");
		decimal minQty = 0.001m, stepSize = 0.001m, tickSize = 0.1m;
		foreach (var filter in filters.EnumerateArray())
		{
			var ft = filter.TryGetProperty("filterType", out var ftEl) ? ftEl.GetString() : null;
			if (ft == "LOT_SIZE")
			{
				if (filter.TryGetProperty("minQty", out var minEl)) minQty = ExchangeClientHelpers.ParseDecimal(minEl);
				if (filter.TryGetProperty("stepSize", out var stepEl)) stepSize = ExchangeClientHelpers.ParseDecimal(stepEl);
			}
			else if (ft == "PRICE_FILTER")
			{
				if (filter.TryGetProperty("tickSize", out var tsEl2)) tickSize = ExchangeClientHelpers.ParseDecimal(tsEl2);
			}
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
			throw new ExchangeClientException("Binance 凭证缺失。");
		}
	}

	private static HttpClient BuildHttpClient(string baseUrl, int timeoutSeconds)
	{
		return new HttpClient
		{
			BaseAddress = new Uri(baseUrl),
			Timeout = TimeSpan.FromSeconds(timeoutSeconds)
		};
	}

	private static async Task<JsonDocument> ReadAsJsonAsync(HttpResponseMessage response)
	{
		var content = await response.Content.ReadAsStringAsync();
		if (!response.IsSuccessStatusCode)
		{
			throw new ExchangeClientException($"Binance 接口错误: {(int)response.StatusCode} {content}");
		}

		return JsonDocument.Parse(content);
	}

	private static string BuildQueryString(IReadOnlyDictionary<string, string> parameters)
	{
		return string.Join("&", parameters.Select(item => $"{item.Key}={Uri.EscapeDataString(item.Value)}"));
	}
}
