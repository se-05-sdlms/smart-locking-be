using Microsoft.Extensions.Options;
using smart_locking_be.Application.DTOs.Payments;
using smart_locking_be.Application.Exceptions;
using smart_locking_be.Infrastructure.Options;
using smart_locking_be.Infrastructure.Services;
using System.Text.Json;

namespace smart_locking_be.Tests.Services;

public sealed class PayOSPaymentGatewayServiceUnitTests
{
    [Fact]
    [Trait("Category", "PAYOS-GATEWAY")]
    public async Task CreatePaymentLinkAsync_MissingCredentials_ThrowsInternalServer()
    {
        var service = new PayOSPaymentGatewayService(Options.Create(new PayOSOptions()));

        await Assert.ThrowsAsync<InternalServerException>(() => service.CreatePaymentLinkAsync(
            new CreatePaymentLinkRequest(1001, 10000, "Overdue fee", "https://app.example.com/ok", "https://app.example.com/cancel")));
    }

    [Theory]
    [InlineData(0, 10000, "Desc", "https://app.example.com/ok", "https://app.example.com/cancel")]
    [InlineData(1001, 0, "Desc", "https://app.example.com/ok", "https://app.example.com/cancel")]
    [InlineData(1001, 10000, "", "https://app.example.com/ok", "https://app.example.com/cancel")]
    [InlineData(1001, 10000, "Desc", "ftp://app.example.com/ok", "https://app.example.com/cancel")]
    [InlineData(1001, 10000, "Desc", "https://app.example.com/ok", "not-a-url")]
    [Trait("Category", "PAYOS-GATEWAY")]
    public async Task CreatePaymentLinkAsync_InvalidRequest_ThrowsBadRequest(
        long orderCode, int amount, string description, string returnUrl, string cancelUrl)
    {
        var service = CreateConfiguredService();

        await Assert.ThrowsAsync<BadRequestException>(() => service.CreatePaymentLinkAsync(
            new CreatePaymentLinkRequest(orderCode, amount, description, returnUrl, cancelUrl)));
    }

    [Fact]
    [Trait("Category", "PAYOS-GATEWAY")]
    public async Task GatewayMethods_PreCancelledToken_ThrowOperationCanceled()
    {
        var service = CreateConfiguredService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CreatePaymentLinkAsync(
            new CreatePaymentLinkRequest(1001, 10000, "Desc", "https://app.example.com/ok", "https://app.example.com/cancel"),
            cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.GetPaymentLinkStatusAsync(1001, cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.CancelPaymentLinkAsync(1001, cts.Token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => service.GetPaymentLinkInformationAsync(1001, cts.Token));
    }

    [Fact]
    [Trait("Category", "PAYOS-GATEWAY")]
    public void VerifyWebhook_BlankSignatureOrNonObjectData_ThrowsBadRequest()
    {
        var service = CreateConfiguredService();
        JsonElement arrayElement = JsonDocument.Parse("[]").RootElement;
        JsonElement objectElement = JsonDocument.Parse("{}").RootElement;

        Assert.Throws<BadRequestException>(() =>
            service.VerifyWebhook(new PayOSWebhookPayload("00", "ok", true, arrayElement, "sig")));
        Assert.Throws<BadRequestException>(() =>
            service.VerifyWebhook(new PayOSWebhookPayload("00", "ok", true, objectElement, " ")));
    }

    [Fact]
    [Trait("Category", "PAYOS-GATEWAY")]
    public void VerifyWebhook_InvalidSignature_ThrowsBadRequest()
    {
        var service = CreateConfiguredService();
        JsonElement data = JsonDocument.Parse("""
        {
          "orderCode": 123456,
          "amount": 10000,
          "description": "Test",
          "accountNumber": "123456",
          "reference": "REF123",
          "transactionDateTime": "2026-11-20 12:00:00",
          "currency": "VND",
          "paymentLinkId": "link-1",
          "code": "00",
          "desc": "success",
          "counterAccountBankId": "",
          "counterAccountBankName": "",
          "counterAccountName": "",
          "counterAccountNumber": "",
          "virtualAccountName": "",
          "virtualAccountNumber": ""
        }
        """).RootElement;

        Assert.Throws<BadRequestException>(() =>
            service.VerifyWebhook(new PayOSWebhookPayload("00", "success", true, data, "invalid-hmac-signature")));
    }

    private static PayOSPaymentGatewayService CreateConfiguredService() =>
        new(Options.Create(new PayOSOptions
        {
            ClientId = "test-client-id",
            ApiKey = "test-api-key",
            ChecksumKey = "test-checksum-key"
        }));
}
