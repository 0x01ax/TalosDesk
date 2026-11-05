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
