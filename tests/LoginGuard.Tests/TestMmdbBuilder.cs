using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NetPress.Plugins.LoginGuard.Tests;

/// <summary>
/// 轻量二进制 MMDB 构造器：生成符合 MaxMind DB 规范的真实 .mmdb 测试文件，
/// 让单元测试直接通过真实 MaxMind.Db.Reader 验证 GeoLite2 / GeoCN / 纯真扁平 / ASN 解析与热重载。
/// </summary>
internal sealed class TestMmdbBuilder
{
    private static readonly byte[] MetadataMarker =
        [0xAB, 0xCD, 0xEF, (byte)'M', (byte)'a', (byte)'x', (byte)'M', (byte)'i', (byte)'n', (byte)'d', (byte)'.', (byte)'c', (byte)'o', (byte)'m'];
    private readonly List<Node> _nodes = [new Node()];
    private readonly List<byte> _dataSection = [];
    private readonly string _databaseType;
    private readonly int _ipVersion;

    public TestMmdbBuilder(string databaseType, int ipVersion = 6)
    {
        _databaseType = databaseType;
        _ipVersion = ipVersion;
    }

    public TestMmdbBuilder AddCidr(string ipText, int prefixLen, Dictionary<string, object> record)
    {
        var ip = IPAddress.Parse(ipText);
        var bytes = ToBits(ip, _ipVersion);
        var totalBits = _ipVersion == 6 ? 128 : 32;
        if (_ipVersion == 6 && ip.AddressFamily == AddressFamily.InterNetwork)
        {
            // IPv4 映射到 ::/96 区间（MaxMind IPv6 树标准布局）。
            prefixLen += 96;
        }

        var dataOffset = EncodeValue(record);
        var nodeIdx = 0;
        for (var bit = 0; bit < prefixLen && bit < totalBits; bit++)
        {
            var isRight = ((bytes[bit / 8] >> (7 - (bit % 8))) & 1) == 1;
            if (bit == prefixLen - 1)
            {
                if (isRight) _nodes[nodeIdx].RightDataOffset = dataOffset;
                else _nodes[nodeIdx].LeftDataOffset = dataOffset;
            }
            else
            {
                var next = isRight ? _nodes[nodeIdx].RightChild : _nodes[nodeIdx].LeftChild;
                if (next is null)
                {
                    next = _nodes.Count;
                    _nodes.Add(new Node());
                    if (isRight) _nodes[nodeIdx].RightChild = next;
                    else _nodes[nodeIdx].LeftChild = next;
                }

                nodeIdx = next.Value;
            }
        }

        return this;
    }

    public byte[] BuildBytes()
    {
        var nodeCount = _nodes.Count;
        var tree = new byte[nodeCount * 8]; // 32-bit record size (8 bytes per node)
        for (var i = 0; i < nodeCount; i++)
        {
            var n = _nodes[i];
            var leftVal = ResolvePointer(n.LeftChild, n.LeftDataOffset, nodeCount);
            var rightVal = ResolvePointer(n.RightChild, n.RightDataOffset, nodeCount);
            BinaryPrimitives.WriteUInt32BigEndian(tree.AsSpan(i * 8, 4), (uint)leftVal);
            BinaryPrimitives.WriteUInt32BigEndian(tree.AsSpan(i * 8 + 4, 4), (uint)rightVal);
        }

        var metadata = new Dictionary<string, object>
        {
            ["node_count"] = (uint)nodeCount,
            ["record_size"] = (ushort)32,
            ["ip_version"] = (ushort)_ipVersion,
            ["database_type"] = _databaseType,
            ["binary_format_major_version"] = (ushort)2,
            ["binary_format_minor_version"] = (ushort)0,
            ["build_epoch"] = (ulong)1735084800UL,
            ["languages"] = new List<object> { "zh-CN", "en" },
            ["description"] = new Dictionary<string, object> { ["en"] = "LoginGuard Test Fixture" },
        };

        var metaBuf = new List<byte>();
        EncodeValueInto(metaBuf, metadata);

        using var ms = new MemoryStream();
        ms.Write(tree);
        ms.Write(new byte[16]); // 16-byte null separator between tree and data section
        ms.Write(_dataSection.ToArray());
        ms.Write(MetadataMarker);
        ms.Write(metaBuf.ToArray());
        return ms.ToArray();
    }

    public string WriteToTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lg-test-{Guid.NewGuid():N}.mmdb");
        File.WriteAllBytes(path, BuildBytes());
        return path;
    }

    private static int ResolvePointer(int? child, int? dataOffset, int nodeCount)
    {
        if (child is { } c) return c;
        if (dataOffset is { } d) return nodeCount + 16 + d;
        return nodeCount; // empty leaf
    }

    private static byte[] ToBits(IPAddress ip, int ipVersion)
    {
        if (ipVersion == 4)
        {
            return ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv4MappedToIPv6
                ? ip.MapToIPv4().GetAddressBytes()
                : ip.GetAddressBytes();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var buf = new byte[16];
            ip.GetAddressBytes().CopyTo(buf, 12);
            return buf;
        }

        return ip.GetAddressBytes();
    }

    private int EncodeValue(object value)
    {
        var offset = _dataSection.Count;
        EncodeValueInto(_dataSection, value);
        return offset;
    }

    private static void EncodeValueInto(List<byte> buf, object value)
    {
        switch (value)
        {
            case string s:
                var utf8 = Encoding.UTF8.GetBytes(s);
                WriteControl(buf, 2, utf8.Length);
                buf.AddRange(utf8);
                break;
            case double d:
                WriteControl(buf, 3, 8);
                Span<byte> db = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(db, d);
                buf.AddRange(db.ToArray());
                break;
            case ushort u16:
                WriteUnsigned(buf, 5, u16);
                break;
            case uint u32:
                WriteUnsigned(buf, 6, u32);
                break;
            case int i32:
                WriteUnsigned(buf, 6, (ulong)i32);
                break;
            case ulong u64:
                WriteExtendedUnsigned(buf, 9, u64);
                break;
            case Dictionary<string, object> map:
                WriteControl(buf, 7, map.Count);
                foreach (var (k, v) in map)
                {
                    EncodeValueInto(buf, k);
                    EncodeValueInto(buf, v);
                }
                break;
            case List<object> list:
                WriteExtendedControl(buf, 11, list.Count);
                foreach (var item in list)
                {
                    EncodeValueInto(buf, item);
                }
                break;
            default:
                throw new NotSupportedException($"Unsupported test MMDB value type: {value.GetType().Name}");
        }
    }

    private static void WriteUnsigned(List<byte> buf, int type, ulong val)
    {
        var bytes = ToMinimalBigEndian(val);
        WriteControl(buf, type, bytes.Length);
        buf.AddRange(bytes);
    }

    private static void WriteExtendedUnsigned(List<byte> buf, int fullType, ulong val)
    {
        var bytes = ToMinimalBigEndian(val);
        WriteExtendedControl(buf, fullType, bytes.Length);
        buf.AddRange(bytes);
    }

    private static void WriteControl(List<byte> buf, int type, int size)
    {
        if (size < 29)
        {
            buf.Add((byte)((type << 5) | size));
        }
        else if (size < 285)
        {
            buf.Add((byte)((type << 5) | 29));
            buf.Add((byte)(size - 29));
        }
        else
        {
            buf.Add((byte)((type << 5) | 30));
            var rem = size - 285;
            buf.Add((byte)(rem >> 8));
            buf.Add((byte)(rem & 0xFF));
        }
    }

    private static void WriteExtendedControl(List<byte> buf, int fullType, int size)
    {
        var extByte = (byte)(fullType - 7);
        if (size < 29)
        {
            buf.Add((byte)size);
            buf.Add(extByte);
        }
        else
        {
            buf.Add(29);
            buf.Add(extByte);
            buf.Add((byte)(size - 29));
        }
    }

    private static byte[] ToMinimalBigEndian(ulong val)
    {
        if (val == 0) return [];
        Span<byte> tmp = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(tmp, val);
        var start = 0;
        while (start < 8 && tmp[start] == 0) start++;
        return tmp[start..].ToArray();
    }

    private sealed class Node
    {
        public int? LeftChild;
        public int? RightChild;
        public int? LeftDataOffset;
        public int? RightDataOffset;
    }
}
