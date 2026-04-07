namespace CryptoTrader.Core;

public sealed record ExchangeCredentials(
	string ApiKey,
	string ApiSecret,
	string? Passphrase = null);

public sealed class ExchangeClientOptions
{
	public string BaseUrl { get; init; } = string.Empty;
	public decimal TakerFeeRate { get; init; }
	public string MarginAsset { get; init; } = "USDT";
	public int TimeoutSeconds { get; init; } = 10;
	public int RecvWindowMs { get; init; } = 5000;
	public bool Enabled { get; init; } = true;
	public ExchangeCredentials Credentials { get; init; } = new(string.Empty, string.Empty, null);
}

public sealed class ExchangesOptions
{
	public ExchangeClientOptions Binance { get; init; } = new();
	public ExchangeClientOptions Bybit { get; init; } = new();
	public ExchangeClientOptions Okex { get; init; } = new();
}
