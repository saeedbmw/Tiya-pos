using System.Net;
using System.Net.Http;
using System.Text;
using TiyaPos.Services;
using Xunit;

namespace TiyaPos.Stage61.Tests;

public sealed class WooCommerceReadServiceTests
{
    [Fact]
    public async Task Reads_products_and_categories_using_authenticated_get_requests_only()
    {
        var handler = new StubHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ck_test:cs_test")),
                request.Headers.Authorization?.ToString());
            Assert.Contains("per_page=100", request.RequestUri!.Query);

            var body = request.RequestUri.AbsolutePath.EndsWith("/products/categories", StringComparison.Ordinal)
                ? """[{"id":7,"name":"لباس کودک","slug":"kids","parent":0,"count":3}]"""
                : """[{"id":91,"name":"هودی","sku":"KID-091","type":"variable","status":"publish","regular_price":"1199000","sale_price":"","on_sale":false,"categories":[{"id":7}],"variations":[101,102]}]""";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        using var client = new HttpClient(handler);
        var service = new WooCommerceReadService(client,
            new WooCommerceCredentials("https://tiyamode.ir", "ck_test", "cs_test"));

        var categories = await service.GetCategoriesAsync();
        var products = await service.GetProductsAsync();

        var category = Assert.Single(categories);
        Assert.Equal(7, category.Id);
        Assert.Equal("kids", category.Slug);
        var product = Assert.Single(products);
        Assert.Equal(91, product.Id);
        Assert.Equal("KID-091", product.Sku);
        Assert.Equal("variable", product.Type);
        Assert.Equal("1199000", product.RegularPrice);
        Assert.Equal(new long[] { 7 }, product.CategoryIds);
        Assert.Equal(new long[] { 101, 102 }, product.VariationIds);
    }

    [Fact]
    public async Task Reads_all_pages_when_a_page_is_full()
    {
        var requestedPages = new List<int>();
        var handler = new StubHandler((request, _) =>
        {
            var pageText = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["page"];
            var page = int.Parse(pageText!);
            requestedPages.Add(page);
            var body = page == 1
                ? "[" + string.Join(",", Enumerable.Range(1, 100).Select(id => $$"""{"id":{{id}},"name":"P{{id}}"}""")) + "]"
                : """[{"id":101,"name":"P101"}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        });

        using var client = new HttpClient(handler);
        var service = new WooCommerceReadService(client,
            new WooCommerceCredentials("https://tiyamode.ir", "ck_test", "cs_test"));

        var categories = await service.GetCategoriesAsync();

        Assert.Equal(101, categories.Count);
        Assert.Equal(new[] { 1, 2 }, requestedPages);
    }

    [Fact]
    public async Task Does_not_include_response_body_or_credentials_in_http_error()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("sensitive server detail")
        }));
        using var client = new HttpClient(handler);
        var service = new WooCommerceReadService(client,
            new WooCommerceCredentials("https://tiyamode.ir", "ck_private", "cs_private"));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => service.GetProductsAsync());

        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.DoesNotContain("ck_private", error.Message);
        Assert.DoesNotContain("cs_private", error.Message);
        Assert.DoesNotContain("sensitive server detail", error.Message);
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
