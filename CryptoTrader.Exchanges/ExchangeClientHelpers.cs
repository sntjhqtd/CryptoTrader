using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CryptoTrader.Core;

namespace CryptoTrader.Exchanges;

internal static class ExchangeClientHelpers
{
	public static string SignHexSha256(string secret, string payload)
	{
		var key = Encoding.UTF8.GetBytes(secret);
		var data = Encoding.UTF8.GetBytes(payload);
		using var hmac = new HMACSHA256(key);
		var hash = hmac.ComputeHash(data);
		return Convert.ToHexString(hash).ToLowerInvariant();
	}

	public static string SignBase64Sha256(string secret, string payload)
	{
		var key = Encoding.UTF8.GetBytes(secret);
		var data = Encoding.UTF8.GetBytes(payload);
		using var hmac = new HMACSHA256(key);
		var hash = hmac.ComputeHash(data);
		return Convert.ToBase64String(hash);
	}

	public static decimal ParseDecimal(JsonElement element)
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

	public static async Task<JsonDocument> ReadAsJsonAsync(HttpResponseMessage response, string exchange)
	{
		var content = await response.Content.ReadAsStringAsync();
		if (!response.IsSuccessStatusCode)
		{
			throw new ExchangeClientException($"{exchange} 接口错误: {(int)response.StatusCode} {content}");
		}

		return JsonDocument.Parse(content);
	}
}
