using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TiyaPos.Services;

public sealed record WooCommerceCredentials(string BaseUrl, string ConsumerKey, string ConsumerSecret);

public sealed record WooCommerceCategory(
    long Id,
    string Name,
    string Slug,
    long ParentId,
    int ProductCount);

public sealed record WooCommerceProduct(
    long Id,
    string Name,
    string Sku,
    string Type,
    string Status,
    string RegularPrice,
    string SalePrice,
    bool OnSale,
    IReadOnlyList<long> CategoryIds,
    IReadOnlyList<long> VariationIds);

/// <summary>
/// Reads the locally DPAPI-protected WooCommerce credentials. Credentials never enter the database,
/// project configuration, audit log, or application logs.
/// </summary>
public sealed class WooCommerceCredentialsStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("TIYA-POS-WooCommerce-v1");
    private readonly string _path;

    public WooCommerceCredentialsStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TIYA POS", "Secrets", "woocommerce.dpapi");
    }

    public WooCommerceCredentials Load()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WooCommerce credentials are protected for the current Windows user.");

        if (!File.Exists(_path))
            throw new FileNotFoundException("WooCommerce credential file was not found.", _path);

        byte[]? cipher = null;
        byte[]? plain = null;
        try
        {
            cipher = File.ReadAllBytes(_path);
            plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            using var document = JsonDocument.Parse(plain);
            var root = document.RootElement;

            var baseUrl = root.GetProperty("BaseUrl").GetString()?.Trim();
            var consumerKey = root.GetProperty("ConsumerKey").GetString()?.Trim();
            var consumerSecret = root.GetProperty("ConsumerSecret").GetString()?.Trim();

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrWhiteSpace(consumerKey) ||
                string.IsNullOrWhiteSpace(consumerSecret))
                throw new InvalidDataException("WooCommerce credentials are incomplete or the site URL is not HTTPS.");

            return new WooCommerceCredentials(uri.ToString().TrimEnd('/'), consumerKey, consumerSecret);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidDataException("WooCommerce credentials could not be decrypted for the current Windows user.", ex);
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
            if (cipher is not null) CryptographicOperations.ZeroMemory(cipher);
        }
    }
}

/// <summary>Read-only WooCommerce REST API client. This client exposes GET operations only.</summary>
public sealed class WooCommerceReadService
{
    private const int PageSize = 100;
    private const int MaximumPages = 1000;
    private readonly HttpClient _httpClient;
    private readonly Uri _siteUri;
    private readonly AuthenticationHeaderValue _authorization;

    public WooCommerceReadService(HttpClient httpClient, WooCommerceCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(credentials);
        if (!Uri.TryCreate(credentials.BaseUrl, UriKind.Absolute, out var siteUri) ||
            siteUri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("WooCommerce site URL must be an absolute HTTPS URL.", nameof(credentials));
        if (string.IsNullOrWhiteSpace(credentials.ConsumerKey) || string.IsNullOrWhiteSpace(credentials.ConsumerSecret))
            throw new ArgumentException("WooCommerce API credentials are required.", nameof(credentials));

        _httpClient = httpClient;
        _siteUri = new Uri(siteUri.ToString().TrimEnd('/') + "/", UriKind.Absolute);
        var tokenBytes = Encoding.UTF8.GetBytes(credentials.ConsumerKey + ":" + credentials.ConsumerSecret);
        try
        {
            _authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(tokenBytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tokenBytes);
        }
    }

    public Task<IReadOnlyList<WooCommerceCategory>> GetCategoriesAsync(CancellationToken cancellationToken = default) =>
        GetAllAsync("products/categories?hide_empty=false", ParseCategory, cancellationToken);

    public Task<IReadOnlyList<WooCommerceProduct>> GetProductsAsync(CancellationToken cancellationToken = default) =>
        GetAllAsync("products?status=any", ParseProduct, cancellationToken);

    private async Task<IReadOnlyList<T>> GetAllAsync<T>(
        string resource,
        Func<JsonElement, T> parse,
        CancellationToken cancellationToken)
    {
        var results = new List<T>();
        for (var page = 1; page <= MaximumPages; page++)
        {
            var separator = resource.Contains('?') ? "&" : "?";
            var uri = new Uri(_siteUri,
                $"wp-json/wc/v3/{resource}{separator}per_page={PageSize}&page={page}&orderby=id&order=asc");

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Authorization = _authorization;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"WooCommerce read request failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                    null, response.StatusCode);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("WooCommerce returned an unexpected response format.");

            var count = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                results.Add(parse(item));
                count++;
            }

            if (count < PageSize) return results;
        }

        throw new InvalidDataException("WooCommerce pagination exceeded the safety limit.");
    }

    private static WooCommerceCategory ParseCategory(JsonElement item) => new(
        GetInt64(item, "id"),
        GetString(item, "name"),
        GetString(item, "slug"),
        GetInt64(item, "parent"),
        checked((int)GetInt64(item, "count")));

    private static WooCommerceProduct ParseProduct(JsonElement item)
    {
        var categories = new List<long>();
        if (item.TryGetProperty("categories", out var categoryArray) && categoryArray.ValueKind == JsonValueKind.Array)
            foreach (var category in categoryArray.EnumerateArray())
                categories.Add(GetInt64(category, "id"));

        var variations = new List<long>();
        if (item.TryGetProperty("variations", out var variationArray) && variationArray.ValueKind == JsonValueKind.Array)
            foreach (var variation in variationArray.EnumerateArray())
                if (variation.ValueKind == JsonValueKind.Number && variation.TryGetInt64(out var variationId))
                    variations.Add(variationId);

        return new WooCommerceProduct(
            GetInt64(item, "id"),
            GetString(item, "name"),
            GetString(item, "sku"),
            GetString(item, "type"),
            GetString(item, "status"),
            GetString(item, "regular_price"),
            GetString(item, "sale_price"),
            item.TryGetProperty("on_sale", out var onSale) && onSale.ValueKind == JsonValueKind.True,
            categories,
            variations);
    }

    private static long GetInt64(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number : 0;

    private static string GetString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
}
