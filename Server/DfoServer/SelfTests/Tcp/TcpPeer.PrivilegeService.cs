using static DfoServer.Testing.TestCheck;
using System.IO.Compression;

namespace DfoServer.Testing;

internal sealed partial class TcpPeer
{
    internal byte[] PrivilegeSelectionRoster { get; private set; } = [];
    internal byte[] PrivilegeServiceInformation { get; private set; } = [];

    internal void ReadPrivilegeSelectionEvent()
    {
        var packet = Expect(0, 108);
        That(packet.Protected, "首次选角活动目录沿原生保护帧传输");
        using var input = new MemoryStream(packet.Body, writable: false);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        byte[] plain = new byte[19];
        int count = zlib.ReadAtLeast(plain, plain.Length, throwOnEndOfStream: false);
        // 独立原生合同：u16条数1、u16事件2484、u32值1、两个空串、扩展0、数值段数0。
        Bytes(plain.AsSpan(0, count), [1, 0, 0xB4, 9, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            "首份角色名册前启用礼遇框体目录，不提前投影角色活动或遗漏尾段");
        That(zlib.ReadByte() == -1, "选角最小活动目录正文完整消费");
    }

    void ReadPrivilegeServiceInitialization()
    {
        byte[] roster = Expect(0, 1643).Body;
        That(roster.Length == 62 * 8, "礼遇名册严格初始化62个8字节角色槽");
        for (int index = 0; index < 62; index++)
            That((U32(roster, index * 8) == uint.MaxValue || U32(roster, index * 8) == index) &&
                U32(roster, index * 8 + 4) <= 2, "礼遇名册不冒用角色UID或附加未知状态");
        PrivilegeServiceInformation = Expect(0, 1644).Body;
        That(PrivilegeServiceInformation.Length == 21 && U32(PrivilegeServiceInformation, 0) <= 2 &&
            PrivilegeServiceInformation[8] <= 1 &&
            (U32(PrivilegeServiceInformation, 0) == 0 || U32(PrivilegeServiceInformation, 4) == 0),
            "礼遇本人状态完整21字节，未购买或过期不残留有效期限");
    }
}
