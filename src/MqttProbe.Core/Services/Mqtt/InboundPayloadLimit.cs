using MqttProbe.Core.Models.Configuration;
using MqttProbe.Core.Services.Configuration;

namespace MqttProbe.Core.Services.Mqtt;

internal static class InboundPayloadLimit
{
    public static bool IsExceeded(long payloadLength, IPerformanceSettings? performanceSettings) =>
        payloadLength > (performanceSettings?.Performance.MaxInboundPayloadBytes
                         ?? PerformanceSettings.DefaultMaxInboundPayloadBytes);
}
