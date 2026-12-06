using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using smart_locking_be.Application.DTOs.Lockers;
using smart_locking_be.Application.Interfaces.Services;

namespace smart_locking_be.Infrastructure.Services;

public sealed class MqttLockerCommandDispatcher(
    IConfiguration configuration,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MqttLockerCommandDispatcher> logger) : ILockerCommandDispatcher
{
    public async Task DispatchUnlockAsync(
        LockerUnlockCommand command,
        CancellationToken cancellationToken = default)
    {
        if (bool.TryParse(configuration["Mqtt:Simulate"], out bool simulate) && simulate)
        {
            var simulator = new MqttLockerListenerService(configuration, serviceScopeFactory,
                serviceScopeFactory.CreateScope().ServiceProvider.GetRequiredService<ILogger<MqttLockerListenerService>>());
            string topic = $"lockers/{command.DeviceIdentifier}/doors/{command.HardwareChannel}/status";
            logger.LogInformation("[SIMULATOR] Scheduled OPEN -> CLOSED for {Topic}", topic);
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300), CancellationToken.None);
                    logger.LogInformation("[SIMULATOR] Opening {Topic}", topic);
                    await simulator.HandleMessageAsync(topic, "OPEN", CancellationToken.None);
                    await Task.Delay(TimeSpan.FromMilliseconds(3500), CancellationToken.None);
                    logger.LogInformation("[SIMULATOR] Auto-closing {Topic}", topic);
                    await simulator.HandleMessageAsync(topic, "CLOSED", CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "[SIMULATOR] Failed simulated cycle for {Topic}", topic);
                }
            }, CancellationToken.None);
            return;
        }

        string host = configuration["Mqtt:Host"]?.Trim() ?? string.Empty;
        if (host.Length == 0)
        {
            throw new InternalServerException("MQTT broker is not configured.");
        }

        int port = int.TryParse(configuration["Mqtt:Port"], out int configuredPort)
            ? configuredPort
            : 8883;
        var optionsBuilder = new MqttClientOptionsBuilder()
            .WithClientId($"boxora-api-{Guid.NewGuid():N}")
            .WithTcpServer(host, port);

        string? username = configuration["Mqtt:Username"];
        if (!string.IsNullOrWhiteSpace(username))
        {
            optionsBuilder.WithCredentials(username, configuration["Mqtt:Password"]);
        }
        bool useTls = !bool.TryParse(configuration["Mqtt:UseTls"], out bool configuredTls) || configuredTls;
        if (useTls)
        {
            optionsBuilder.WithTlsOptions(options =>
            {
                options.UseTls();
            });
        }

        try
        {
            using var client = new MqttClientFactory().CreateMqttClient();
            await client.ConnectAsync(optionsBuilder.Build(), cancellationToken);
            var message = new MqttApplicationMessageBuilder()
                .WithTopic($"lockers/{command.DeviceIdentifier}/doors/{command.HardwareChannel}")
                .WithPayload("OPEN")
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build();
            await client.PublishAsync(message, cancellationToken);
            await client.DisconnectAsync(cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new ServiceUnavailableException(
                LockerErrorCodes.OpenFailed, "Cannot connect to the locker.",
                exception);
        }
    }
}
