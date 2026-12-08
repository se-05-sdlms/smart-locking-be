using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.DeliveryRequests;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Services;

namespace smart_locking_be.Tests.Services;

public sealed class DeepSeekWaybillOcrServiceUnitTests
{
    [Fact]
    [Trait("Category", "WAYBILL-OCR")]
    public async Task ExtractRecipientPhonesAsync_DisabledOrMissingKeyOrEmptyImage_ReturnsFailed()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var httpClient = new HttpClient(handler);

        var disabled = new DeepSeekWaybillOcrService(
            httpClient,
            Options.Create(new DeepSeekOptions { Enabled = false, ApiKey = "key" }),
            NullLogger<DeepSeekWaybillOcrService>.Instance);
        Assert.False((await disabled.ExtractRecipientPhonesAsync([1, 2, 3], "image/jpeg")).Succeeded);

        var noKey = new DeepSeekWaybillOcrService(
            httpClient,
            Options.Create(new DeepSeekOptions { Enabled = true, ApiKey = "" }),
            NullLogger<DeepSeekWaybillOcrService>.Instance);
        Assert.False((await noKey.ExtractRecipientPhonesAsync([1, 2, 3], "image/jpeg")).Succeeded);

        var emptyImage = new DeepSeekWaybillOcrService(
            httpClient,
            Options.Create(new DeepSeekOptions { Enabled = true, ApiKey = "key" }),
            NullLogger<DeepSeekWaybillOcrService>.Instance);
        Assert.False((await emptyImage.ExtractRecipientPhonesAsync([], "image/jpeg")).Succeeded);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    [Trait("Category", "WAYBILL-OCR")]
    public async Task ExtractRecipientPhonesAsync_ValidResponse_NormalizesAndReturnsPhones()
    {
        string payload = """
        {
          "choices": [
            {
              "message": {
                "content": "{\"phones\":[\"+84 901 234 567\",\"0901234567\",\"0987654321\"],\"isMasked\":false}"
              }
            }
          ]
        }
        """;
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        });
        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        WaybillOcrResult result = await service.ExtractRecipientPhonesAsync([1, 2, 3], "image/jpeg");

        Assert.True(result.Succeeded);
        Assert.False(result.IsMasked);
        Assert.Equal(["0901234567", "0987654321"], result.Phones);
    }

    [Fact]
    [Trait("Category", "WAYBILL-OCR")]
    public async Task ExtractRecipientPhonesAsync_HttpErrorOrMalformedJson_ReturnsFailed()
    {
        var errorHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var errorClient = new HttpClient(errorHandler);
        WaybillOcrResult httpError = await CreateService(errorClient).ExtractRecipientPhonesAsync([1, 2], "image/png");
        Assert.False(httpError.Succeeded);

        var badJsonHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not-json", Encoding.UTF8, "application/json")
        });
        using var badJsonClient = new HttpClient(badJsonHandler);
        WaybillOcrResult malformed = await CreateService(badJsonClient).ExtractRecipientPhonesAsync([1, 2], "image/png");
        Assert.False(malformed.Succeeded);
    }

    private static DeepSeekWaybillOcrService CreateService(HttpClient httpClient) =>
        new(
            httpClient,
            Options.Create(new DeepSeekOptions
            {
                Enabled = true,
                ApiKey = "test-key",
                BaseUrl = "https://api.deepseek.example.com",
                Model = "deepseek-chat",
                TimeoutSeconds = 5
            }),
            NullLogger<DeepSeekWaybillOcrService>.Instance);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(responder(request));
        }
    }
}
