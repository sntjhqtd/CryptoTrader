using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

public sealed class OkexPerpClient : IExchangeClient
{
	private readonly HttpClient _httpClient;
	private readonly ExchangeClientOptions _options;
	private readonly Dictionary<string, decimal> _contractSizeCache = [];
	private readonly Dictionary<string, InstrumentInfo> _instrumentInfoCache = new(StringComparer.OrdinalIgnoreCase);

	public OkexPerpClient(ExchangeClientOptions options)
	{
		_options = options;
		_httpClient = new HttpClient
		{
			BaseAddress = new Uri(options.BaseUrl),
			Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds)
		};
	}

	public ExchangeName Name => ExchangeName.Okex;
	public decimal TakerFeeRate => _options.TakerFeeRate;
	public string MarginAsset => _options.MarginAsset;

	public async Task<bool> PingAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/api/v5/public/time", cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<IReadOnlyList<string>> GetTradableSymbolsAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/api/v5/public/instruments?instType=SWAP", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var result = new List<string>();
		foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
		{
			var instId = item.TryGetProperty("instId", out var instEl) ? instEl.GetString() : null;
			var state = item.TryGetProperty("state", out var stateEl) ? stateEl.GetString() : null;
			var settleCcy = item.TryGetProperty("settleCcy", out var settleEl) ? settleEl.GetString() : null;

			if (state == "live"
				&& settleCcy == "USDT"
				&& !string.IsNullOrWhiteSpace(instId))
			{
				result.Add(FromOkxInstrumentId(instId));
			}
		}

		return result;
	}

	public async Task<IReadOnlyList<SymbolMarketSnapshot>> GetMarketSnapshotsAsync(CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/api/v5/market/tickers?instType=SWAP", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var snapshots = new List<SymbolMarketSnapshot>();
		foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
		{
			var instId = item.TryGetProperty("instId", out var instEl) ? instEl.GetString() : null;
			var volCcy24h = item.TryGetProperty("volCcy24h", out var volumeEl) ? ExchangeClientHelpers.ParseDecimal(volumeEl) : 0m;
			var lastPrice = item.TryGetProperty("last", out var priceEl) ? ExchangeClientHelpers.ParseDecimal(priceEl) : 0m;
			var open24h = item.TryGetProperty("open24h", out var openEl) ? ExchangeClientHelpers.ParseDecimal(openEl) : 0m;

			if (string.IsNullOrWhiteSpace(instId))
			{
				continue;
			}

			var symbol = FromOkxInstrumentId(instId);
			if (!symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase) || volCcy24h <= 0m)
			{
				continue;
			}

			var changePercent = open24h > 0m ? (lastPrice - open24h) / open24h : 0m;
			snapshots.Add(new SymbolMarketSnapshot(symbol, Name, lastPrice, volCcy24h * lastPrice, changePercent));
		}

		return snapshots;
	}

	public async Task<Ticker> GetTickerAsync(string symbol, CancellationToken cancellationToken = default)
	{
		var instrumentId = ToOkxInstrumentId(symbol);
		using var response = await _httpClient.GetAsync($"/api/v5/market/ticker?instId={instrumentId}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		if (data.GetArrayLength() == 0)
		{
			throw new ExchangeClientException($"OKX 行情为空: {symbol}");
		}

		var item = data[0];
		var bid = ExchangeClientHelpers.ParseDecimal(item.GetProperty("bidPx"));
		var ask = ExchangeClientHelpers.ParseDecimal(item.GetProperty("askPx"));
		var mark = item.TryGetProperty("last", out var lastPrice) ? ExchangeClientHelpers.ParseDecimal(lastPrice) : (bid + ask) / 2m;
		return new Ticker(symbol, bid, ask, mark, Name, DateTimeOffset.UtcNow);
	}

	public async Task<OrderResult> PlaceOrderAsync(OrderRequest request, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var bodyObject = new Dictionary<string, string>
		{
			["instId"] = ToOkxInstrumentId(request.Symbol),
			["tdMode"] = "cross",
			["side"] = request.Side == OrderSide.Buy ? "buy" : "sell",
			["ordType"] = request.Type == OrderType.Market ? "market" : "limit",
			["sz"] = OkxContracts(request.Symbol, request.Quantity).ToString(CultureInfo.InvariantCulture)
		};

		if (request.Type == OrderType.Limit && request.Price.HasValue)
		{
			bodyObject["px"] = request.Price.Value.ToString(CultureInfo.InvariantCulture);
		}

		var body = JsonSerializer.Serialize(bodyObject);
		var signedRequest = BuildSignedRequest(HttpMethod.Post, "/api/v5/trade/order", body);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		var orderId = data.GetArrayLength() > 0 && data[0].TryGetProperty("ordId", out var orderIdElement)
			? orderIdElement.GetString() ?? string.Empty
			: string.Empty;
		return new OrderResult(orderId, true, request.Quantity, request.Price ?? 0m, "已受理");
	}

	public async Task<decimal> GetAvailableMarginAsync(string asset, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var signedRequest = BuildSignedRequest(HttpMethod.Get, $"/api/v5/account/balance?ccy={asset}", string.Empty);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		if (data.GetArrayLength() == 0)
		{
			return 0m;
		}

		var details = data[0].GetProperty("details");
		if (details.GetArrayLength() == 0)
		{
			return 0m;
		}

		return details[0].TryGetProperty("availBal", out var availBal)
			? ExchangeClientHelpers.ParseDecimal(availBal)
			: 0m;
	}

	private HttpRequestMessage BuildSignedRequest(HttpMethod method, string pathWithQuery, string body)
	{
		var timestamp = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
		var prehash = $"{timestamp}{method.Method.ToUpperInvariant()}{pathWithQuery}{body}";
		var signature = ExchangeClientHelpers.SignBase64Sha256(_options.Credentials.ApiSecret, prehash);

		var request = new HttpRequestMessage(method, pathWithQuery);
		request.Headers.Add("OK-ACCESS-KEY", _options.Credentials.ApiKey);
		request.Headers.Add("OK-ACCESS-SIGN", signature);
		request.Headers.Add("OK-ACCESS-TIMESTAMP", timestamp);
		request.Headers.Add("OK-ACCESS-PASSPHRASE", _options.Credentials.Passphrase ?? string.Empty);
		request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

		if (!string.IsNullOrEmpty(body))
		{
			request.Content = new StringContent(body, Encoding.UTF8, "application/json");
		}

		return request;
	}

	private static string ToOkxInstrumentId(string symbol)
	{
		if (symbol.EndsWith("USDT", StringComparison.OrdinalIgnoreCase))
		{
			var baseAsset = symbol[..^4].ToUpperInvariant();
			return $"{baseAsset}-USDT-SWAP";
		}

		return symbol;
	}

	public async Task InitializeAsync(IReadOnlyList<string> symbols, CancellationToken cancellationToken = default)
	{
		using var response = await _httpClient.GetAsync("/api/v5/public/instruments?instType=SWAP", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var symbolSet = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var item in json.RootElement.GetProperty("data").EnumerateArray())
		{
			var instId = item.TryGetProperty("instId", out var instEl) ? instEl.GetString() : null;
			if (string.IsNullOrWhiteSpace(instId))
			{
				continue;
			}

			var symbol = FromOkxInstrumentId(instId);
			if (!symbolSet.Contains(symbol))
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
		var path = "/api/v5/account/positions?instType=SWAP";
		if (!string.IsNullOrEmpty(symbol))
		{
			path += $"&instId={ToOkxInstrumentId(symbol)}";
		}

		var signedRequest = BuildSignedRequest(HttpMethod.Get, path, string.Empty);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		var positions = new List<Position>();
		foreach (var item in data.EnumerateArray())
		{
			var instId = item.TryGetProperty("instId", out var instEl) ? instEl.GetString() ?? string.Empty : string.Empty;
			var sym = FromOkxInstrumentId(instId);
			var posStr = item.TryGetProperty("pos", out var posEl) ? posEl.GetString() : "0";
			var contracts = decimal.TryParse(posStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : 0m;
			if (contracts == 0m) continue;
			var contractSize = _contractSizeCache.TryGetValue(sym, out var cs) ? cs : 0.01m;
			var avgPx = item.TryGetProperty("avgPx", out var avgEl) ? ExchangeClientHelpers.ParseDecimal(avgEl) : 0m;
			var pnl = item.TryGetProperty("upl", out var uplEl) ? ExchangeClientHelpers.ParseDecimal(uplEl) : 0m;
			positions.Add(new Position(sym, Name, contracts * contractSize, avgPx, pnl, DateTimeOffset.UtcNow));
		}

		return positions;
	}

	public async Task<bool> CancelOrderAsync(string symbol, string orderId, CancellationToken cancellationToken = default)
	{
		EnsureCredentials();
		var body = JsonSerializer.Serialize(new Dictionary<string, string>
		{
			["instId"] = ToOkxInstrumentId(symbol),
			["ordId"] = orderId
		});
		var signedRequest = BuildSignedRequest(HttpMethod.Post, "/api/v5/trade/cancel-order", body);
		using var response = await _httpClient.SendAsync(signedRequest, cancellationToken);
		return response.IsSuccessStatusCode;
	}

	public async Task<FundingRate> GetFundingRateAsync(string symbol, CancellationToken cancellationToken = default)
	{
		var instrumentId = ToOkxInstrumentId(symbol);
		using var response = await _httpClient.GetAsync($"/api/v5/public/funding-rate?instId={instrumentId}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		if (data.GetArrayLength() == 0)
		{
			return new FundingRate(symbol, Name, 0m, DateTimeOffset.UtcNow);
		}

		var item = data[0];
		var rate = item.TryGetProperty("fundingRate", out var rateEl) ? ExchangeClientHelpers.ParseDecimal(rateEl) : 0m;
		var nextTsStr = item.TryGetProperty("nextFundingTime", out var tsEl) ? tsEl.GetString() : null;
		var nextTime = long.TryParse(nextTsStr, out var ts) ? DateTimeOffset.FromUnixTimeMilliseconds(ts) : DateTimeOffset.UtcNow;
		return new FundingRate(symbol, Name, rate, nextTime);
	}

	public async Task<InstrumentInfo> GetInstrumentInfoAsync(string symbol, CancellationToken cancellationToken = default)
	{
		if (_instrumentInfoCache.TryGetValue(symbol, out var cached))
		{
			return cached;
		}

		var instrumentId = ToOkxInstrumentId(symbol);
		using var response = await _httpClient.GetAsync($"/api/v5/public/instruments?instType=SWAP&instId={instrumentId}", cancellationToken);
		var json = await ExchangeClientHelpers.ReadAsJsonAsync(response, "OKX");
		var data = json.RootElement.GetProperty("data");
		if (data.GetArrayLength() == 0)
		{
			throw new ExchangeClientException($"OKX 合约信息为空: {symbol}");
		}

		var instrumentInfo = ParseInstrumentInfo(data[0], symbol);
		_instrumentInfoCache[symbol] = instrumentInfo;
		return instrumentInfo;
	}

	private InstrumentInfo ParseInstrumentInfo(JsonElement item, string symbol)
	{
		var minSz = item.TryGetProperty("minSz", out var minEl) ? ExchangeClientHelpers.ParseDecimal(minEl) : 1m;
		var lotSz = item.TryGetProperty("lotSz", out var lotEl) ? ExchangeClientHelpers.ParseDecimal(lotEl) : 1m;
		var ctVal = item.TryGetProperty("ctVal", out var ctEl) ? ExchangeClientHelpers.ParseDecimal(ctEl) : 0.01m;
		var tickSz = item.TryGetProperty("tickSz", out var tickEl) ? ExchangeClientHelpers.ParseDecimal(tickEl) : 0.1m;
		_contractSizeCache[symbol] = ctVal;
		var stepInBase = lotSz * ctVal;
		return new InstrumentInfo(symbol, Name, minSz * ctVal, stepInBase, tickSz, ctVal, CountDecimals(stepInBase), CountDecimals(tickSz));
	}

	private decimal OkxContracts(string symbol, decimal baseQty)
	{
		var ctVal = _contractSizeCache.TryGetValue(symbol, out var cs) ? cs : 0.01m;
		return Math.Max(1m, Math.Floor(baseQty / ctVal));
	}

	private static string FromOkxInstrumentId(string instrumentId)
	{
		var parts = instrumentId.Split('-');
		return parts.Length >= 2 ? parts[0] + parts[1] : instrumentId;
	}

	private static int CountDecimals(decimal value)
	{
		var str = value.ToString("G", CultureInfo.InvariantCulture);
		var dotIndex = str.IndexOf('.');
		return dotIndex < 0 ? 0 : str.Length - dotIndex - 1;
	}

	private void EnsureCredentials()
	{
		if (string.IsNullOrWhiteSpace(_options.Credentials.ApiKey)
			|| string.IsNullOrWhiteSpace(_options.Credentials.ApiSecret)
			|| string.IsNullOrWhiteSpace(_options.Credentials.Passphrase))
		{
			throw new ExchangeClientException("OKX 凭证缺失。");
		}
	}
}
