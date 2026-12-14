using System.Net;
using System.Net.Sockets;

namespace NasAmp.Media;

public interface ICastLocalAddressSelector
{
    IPAddress SelectAddress(IPAddress receiverAddress);
}

public sealed class RouteCastLocalAddressSelector : ICastLocalAddressSelector
{
    public IPAddress SelectAddress(IPAddress receiverAddress)
    {
        if (receiverAddress.AddressFamily == AddressFamily.InterNetworkV6)
            throw new InvalidOperationException("IPv6 media advertisement is not supported yet.");

        using var socket = new Socket(
            AddressFamily.InterNetwork,
            SocketType.Dgram,
            ProtocolType.Udp);
        socket.Connect(new IPEndPoint(receiverAddress, 9));
        if (socket.LocalEndPoint is not IPEndPoint local
            || IPAddress.IsLoopback(local.Address)
            || local.Address.Equals(IPAddress.Any))
            throw new InvalidOperationException(
                $"No usable LAN address routes to Cast receiver {receiverAddress}.");

        return local.Address;
    }
}
