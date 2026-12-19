using Amazon.Lambda.Core;
using Proxylity.UdpGateway.LambdaSdk;

[assembly: LambdaSerializer(typeof(UdpGatewayLambdaJsonSerializer))]

namespace lobby;

public class Function
{
    static readonly Handler Handler = new();

    public static Task<UdpGatewayBatchResponse> FunctionHandler(
        UdpGatewayBatchRequest request,
        ILambdaContext context) =>
        UdpGatewayBatchProcessor.ProcessAsync(Handler, request, context);
}
