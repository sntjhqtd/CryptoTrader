using System.Text.Json;
using CryptoTrader.Arbitrage;
using CryptoTrader.Core;

namespace CryptoTrader.App;

public sealed class AppConfig
{
	public ArbitrageSettings Arbitrage { get; init; } = new();
	public ExchangesOptions Exchanges { get; init; } = new();
}

public static class AppConfigLoader
{
	public static AppConfig Load()
	{
		var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
		if (!File.Exists(path))
		{
			path = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
		}

		if (!File.Exists(path))
		{
			return new AppConfig();
		}

		var json = File.ReadAllText(path);
		var config = JsonSerializer.Deserialize<AppConfig>(json, new JsonSerializerOptions
		{
			PropertyNameCaseInsensitive = true
		});

		return config ?? new AppConfig();
	}
}
