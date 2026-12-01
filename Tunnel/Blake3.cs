using System.Buffers.Binary;

namespace TalosDesk.Tunnel;

/// <summary>
/// BLAKE3 的最小实现:只做「单块/单 chunk 的哈希与 keyed 哈希」,
/// 因为 SS2022 唯一用到它的地方是 subkey = BLAKE3(key=PSK, data=salt),
/// 输入最长 32 字节。
///
/// 【为什么不引库】一份 BLAKE3 依赖为了几十字节的输入不值得:
/// 单 chunk 的压缩函数一百来行,配合官方测试向量就能钉死正确性。
/// 输入超过 1024 字节时明确抛错,而不是偷偷算错。
/// </summary>
internal static class Blake3
{
    private const int BlockLen = 64;
    private const int ChunkLen = 1024;

    private const uint FlagChunkStart = 1 << 0;
    private const uint FlagChunkEnd = 1 << 1;
    private const uint FlagParent = 1 << 2;
    private const uint FlagRoot = 1 << 3;
    private const uint FlagKeyedHash = 1 << 4;

    private static readonly uint[] Iv =
    {
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
        0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    };

    private static readonly byte[] Permutation = { 2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8 };

    /// <summary>不带密钥的哈希(测试用)。</summary>
    public static byte[] Hash(ReadOnlySpan<byte> input) => SingleChunk(Iv, input, 0);

    /// <summary>SS2022 的会话子密钥:BLAKE3 keyed hash(PSK, salt)。</summary>
    public static byte[] KeyedHash(ReadOnlySpan<byte> key, ReadOnlySpan<byte> input)
    {
        if (key.Length != 32)
            throw new TunnelException("BLAKE3 的密钥必须是 32 字节");

        var cv = new uint[8];
        for (var i = 0; i < 8; i++)
            cv[i] = BinaryPrimitives.ReadUInt32LittleEndian(key[(i * 4)..]);

        return SingleChunk(cv, input, FlagKeyedHash);
    }

    private static byte[] SingleChunk(uint[] key, ReadOnlySpan<byte> input, uint flags)
    {
        if (input.Length > ChunkLen)
            throw new TunnelException("BLAKE3 输入超过 1024 字节(本实现只做单 chunk)");

        var blocks = Math.Max(1, (input.Length + BlockLen - 1) / BlockLen);
        var cv = (uint[])key.Clone();

        for (var index = 0; index < blocks; index++)
        {
            var start = index * BlockLen;
            var length = Math.Min(BlockLen, input.Length - start);
            var block = new uint[16];
            var words = new byte[BlockLen];
            if (length > 0)
                input.Slice(start, length).CopyTo(words);
            for (var i = 0; i < 16; i++)
                block[i] = BinaryPrimitives.ReadUInt32LittleEndian(words.AsSpan(i * 4));

            var blockFlags = flags;
            if (index == 0)
                blockFlags |= FlagChunkStart;
            if (index == blocks - 1)
                blockFlags |= FlagChunkEnd | FlagRoot;

            var output = Compress(cv, block, 0, (uint)length, blockFlags);

            if (index == blocks - 1)
            {
                // ROOT:输出就是最后一次压缩的前 8 个 word,按小端铺成 32 字节。
                var result = new byte[32];
                for (var i = 0; i < 8; i++)
                    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i * 4), output[i]);
                return result;
            }

            Array.Copy(output, cv, 8);
        }

        throw new TunnelException("BLAKE3 内部状态异常");
    }

    private static uint[] Compress(uint[] cv, uint[] block, ulong counter, uint blockLength, uint flags)
    {
        var v = new uint[16];
        Array.Copy(cv, 0, v, 0, 8);
        Array.Copy(Iv, 0, v, 8, 4);
        v[12] = (uint)counter;
        v[13] = (uint)(counter >> 32);
        v[14] = blockLength;
        v[15] = flags;

        var m = (uint[])block.Clone();

        for (var round = 0; round < 7; round++)
        {
            G(v, 0, 4, 8, 12, m[0], m[1]);
            G(v, 1, 5, 9, 13, m[2], m[3]);
            G(v, 2, 6, 10, 14, m[4], m[5]);
            G(v, 3, 7, 11, 15, m[6], m[7]);
            G(v, 0, 5, 10, 15, m[8], m[9]);
            G(v, 1, 6, 11, 12, m[10], m[11]);
            G(v, 2, 7, 8, 13, m[12], m[13]);
            G(v, 3, 4, 9, 14, m[14], m[15]);

            if (round < 6)
            {
                var permuted = new uint[16];
                for (var i = 0; i < 16; i++)
                    permuted[i] = m[Permutation[i]];
                m = permuted;
            }
        }

        for (var i = 0; i < 8; i++)
        {
            v[i] ^= v[i + 8];
            v[i + 8] ^= cv[i];
        }

        return v;
    }

    private static void G(uint[] v, int a, int b, int c, int d, uint x, uint y)
    {
        v[a] = v[a] + v[b] + x;
        v[d] = System.Numerics.BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = System.Numerics.BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = v[a] + v[b] + y;
        v[d] = System.Numerics.BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] += v[d];
        v[b] = System.Numerics.BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}
