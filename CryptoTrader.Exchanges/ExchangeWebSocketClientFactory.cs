using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

public static class ExchangeWebSocketClientFactory
{
	public static ExchangeWebSocketClient Create(
		ExchangeName exchange,
		Action<Ticker> onTicker,
		Action<FundingRate> onFundingRate,
		int reconnectDelayMs)
	{
		return exchange switch
		{
			ExchangeName.Binance => new BinanceWebSocketClient(onTicker, onFundingRate, reconnectDelayMs),
			ExchangeName.Bybit => new BybitWebSocketClient(onTicker, onFundingRate, reconnectDelayMs),
			ExchangeName.Okex => new OkxWebSocketClient(onTicker, onFundingRate, reconnectDelayMs),
			_ => throw new NotSupportedException($"暂不支持 {exchange} 的 WebSocket 客户端。")
		};
	}
}