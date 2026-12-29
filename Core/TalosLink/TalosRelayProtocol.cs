using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

// 外层标准 TLS 内的定长配对头。只支持注册/加入同一房间，无任意目标地址指令。
internal static class TalosRelayProtocol
{
    internal const byte Register = 1, Join = 2, Waiting = 3, Paired = 4, Unavailable = 5, Renew = 6;
    internal const int HeaderSize = 69;
    internal static byte[] Access(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    internal static byte[] Header(bool register, string token, byte[] room) =>
        [.. "TLR1"u8, register ? Register : Join, .. Access(token), .. room];
    internal static bool TryRead(byte[] packet, byte[] access, out bool register, out string room)
    {
        register = false;
        room = "";
        if (packet.Length != HeaderSize || !packet.AsSpan(0, 4).SequenceEqual("TLR1"u8)
            || packet[4] is not (Register or Join)
            || !CryptographicOperations.FixedTimeEquals(access, packet.AsSpan(5, 32))) return false;
        register = packet[4] == Register;
        room = Convert.ToHexString(packet.AsSpan(37));
        return true;
    }
}
