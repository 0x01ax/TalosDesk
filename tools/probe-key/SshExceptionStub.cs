// 探针只需要 SshException 这个类型本身,真正的定义在 SshKex.cs 里。
// 那个文件牵涉整条密钥交换,拉进来会带一堆依赖,所以这里放个同签名的最小桩。
namespace TalosDesk.Ssh;

public sealed class SshException : Exception
{
    public SshException(string message) : base(message)
    {
    }

    public SshException(string message, Exception inner) : base(message, inner)
    {
    }
}

// 同理:ISshSigningKey 的真身在 SshAgent.cs,拉进来会带上整条命名管道客户端,
// 探针只需要接口形状。
public interface ISshSigningKey
{
    string Algorithm { get; }
    string Summary { get; }
    byte[] PublicBlob { get; }
    byte[] Sign(byte[] data);
}
