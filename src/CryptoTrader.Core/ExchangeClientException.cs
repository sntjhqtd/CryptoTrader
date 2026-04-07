namespace CryptoTrader.Core;

public sealed class ExchangeClientException : Exception
{
	public ExchangeClientException(string message) : base(message)
	{
	}

	public ExchangeClientException(string message, Exception innerException) : base(message, innerException)
	{
	}
}
