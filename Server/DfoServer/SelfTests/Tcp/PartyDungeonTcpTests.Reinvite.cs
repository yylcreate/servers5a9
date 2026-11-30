using System.Buffers.Binary;
using static DfoServer.Testing.TestCheck;
using static DfoServer.Testing.TcpPeer;

namespace DfoServer.Testing;

internal static partial class PartyDungeonTcpTests
{
    internal static async Task RunReinviteAsync(ServerOptions source, string root, TcpTestResources resources)
    {
        await using var fixture = new TcpTestFixture(source, Path.Combine(root, "party-reinvite"), resources: resources);
        await fixture.StartAsync();
        int associated = 0;
        foreach (ushort exit in new ushort[] { 42, 13 })
        {
            using var group = new Coop(fixture, resources, "rein" + exit, new(38, 2, 1085, 249), [3145], 95, 2);
            var peers = group.Peers;
            uint[] tokens = peers.Select(peer => U32(peer.LoginEndpoint, 5)).ToArray();
            int[] ports = peers.Select(peer => checked((int)U32(peer.LoginEndpoint,
                13 + checked((int)U32(peer.LoginEndpoint, 9))))).ToArray();
            That(tokens.All(token => token != 0) && tokens[0] != tokens[1] && ports[0] == ports[1],
                "双人夹具沿真实原生登录取得独立Native注册token和同一实际监听，不伪造关联值");
            using var nativeAlpha = await NativeChannelTcpTests.Connect(ports[0]);
            using var nativeBeta = await NativeChannelTcpTests.Connect(ports[1]);
            await NativeChannelTcpTests.Send(nativeAlpha, tokens[0]);
            await NativeChannelTcpTests.Send(nativeBeta, tokens[1]);
            associated += 2;
            await NativeChannelTcpTests.Seen(fixture, "native_associated", associated);
            // 这里只证明真实Native TCP关联。Coop的peer=0仍是未赋义请求数据，不模拟ARAD UDP/NAT握手。
            group.Join();
            var initial = group.LastPackets;
            ushort originalId = U16(OwnRosters(initial[0]).Single().Body, 4);
            CheckUpdated(initial, originalId, peers, tokens);
            group.Enter(3, 0); group.Load();

            peers[1].Send(exit);
            var first = group.All(peers[1]);
            CheckExit(first[1], exit, originalId, removed: true);
            var survivor = OwnRosters(first[0]).Last();
            CheckRoster(survivor.Body, originalId, [peers[0].Id], membersOnly: true);
            peers[0].Send(exit);
            var last = group.All();
            CheckExit(last[0], exit, originalId, removed: exit == 13);
            That(last.SelectMany(rows => rows).All(packet => packet is not { Kind: 0, Opcode: 10 }),
                "两次主动退出均不发布强制请出提示");
            ushort expectedId = exit == 42 ? originalId : ushort.MaxValue;
            var menu = new byte[13]; BinaryPrimitives.WriteUInt16LittleEndian(menu, peers[0].Id); menu[2] = 15;
            peers[1].Send(10, menu);
            var menuResult = group.All(peers[1])[1].Single(packet => packet is { Kind: 0, Opcode: 7 });
            That(U16(menuResult.Body, 7) == expectedId,
                "最后CMD42保留原单成员队伍，最后CMD13删除队伍；实际菜单反映两条不同生命周期");

            if (exit == 42)
            {
                // 先缓存尚在招募的原队伍，再通过独立选图触发成员Actor的清除与重建。
                var query = new byte[58]; query[2] = 1; query[23] = 1; query[24] = 6; query[25] = 7;
                BinaryPrimitives.WriteUInt16LittleEndian(query, peers[1].Id);
                BinaryPrimitives.WriteUInt16LittleEndian(query.AsSpan(15), peers[1].Id);
                peers[1].Send(1404, query);
                var listed = peers[1].Expect(0, 9).Body;
                That(U16(listed, 2) == 1, "新加入者仍能从招募目录看到原单人队伍");
                CheckRoster(listed, originalId, [peers[0].Id], membersOnly: false);
                peers[1].Send(15, new byte[4]);
                var selection = group.All(peers[1])[1];
                That(selection.Any(packet => packet is { Kind: 0, Opcode: 6 } && U16(packet.Body) == peers[0].Id),
                    "未组队时开启选图，原队长Actor由真实NOTI6清除");
                peers[1].Send(132);
                var returned = group.All(peers[1])[1];
                That(returned.Any(packet => packet is { Kind: 0, Opcode: 2 } && U16(packet.Body, 121) == peers[0].Id),
                    "未换角回城后真实重建原队长的公开Actor");
            }

            // 保持原游戏连接及端点，不重登、不重发CMD2；只复用现有合法邀请请求。
            peers[0].Send(10, Build(w => { w.Write(peers[1].Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
            var invited = group.All();
            That(invited[0].Any(packet => packet is { Kind: 1, Opcode: 10, Body: [1] }), "原队长重邀返回真实ACK10");
            int inviteIndex = Array.FindIndex(invited[1], packet => packet is { Kind: 0, Opcode: 7 });
            That(inviteIndex > 0 && invited[1][..inviteIndex].Any(packet => packet is { Kind: 0, Opcode: 2 }) &&
                invited[1][inviteIndex].Body.Length == 17 && U16(invited[1][inviteIndex].Body) == peers[0].Id &&
                invited[1][inviteIndex].Body[2] == 0 && U32(invited[1][inviteIndex].Body, 3) == 0,
                "重邀先安装原邀请者Actor，再发送完整17B邀请；不把不明peer字段当关联token");
            peers[0].Send(10, Build(w => { w.Write(peers[1].Id); w.Write((byte)0); w.Write(0u); w.Write(new byte[6]); }));
            var repeatedInvite = group.All();
            That(repeatedInvite[0].Any(packet => packet is { Kind: 1, Opcode: 10, Body: [1] }) &&
                repeatedInvite[1].All(packet => packet is not { Kind: 0, Opcode: 7 }),
                "同一重邀重复请求在完成barrier后仍幂等，只确认发起者，不重复安装邀请");
            peers[1].Send(11, Build(w => { w.Write(peers[0].Id); w.Write((byte)0); w.Write(0u); }));
            var joined = group.All(peers[1]);
            var response = joined[1].Single(packet => packet is { Kind: 1, Opcode: 11 }).Body;
            Bytes(response, Build(w => { w.Write((byte)1); w.Write(peers[0].Id); w.Write((byte)0); }), "同Session再次接受返回准确ACK11");
            var accepted = joined[0].Single(packet => packet is { Kind: 0, Opcode: 8 }).Body;
            Bytes(accepted, Build(w => { w.Write(peers[1].Id); w.Write((byte)0); w.Write(0u); }), "邀请者收到目标的7B接受通知，不携带邀请尾部");
            ushort nextId = U16(OwnRosters(joined[0]).Single().Body, 4);
            That(exit == 42 ? nextId == originalId : nextId != originalId && nextId != ushort.MaxValue,
                "CMD42同队补入，CMD13完整解散后分配新队伍；不硬编码首次ID");
            CheckUpdated(joined, nextId, peers, tokens, existing: exit == 42);
            That(joined.SelectMany(rows => rows).All(packet => packet is not { Kind: 0, Opcode: 9 } ||
                packet.Body.Length < 11 || U16(packet.Body) != 1 || packet.Body[9] != 3 || U16(packet.Body, 4) != nextId),
                "重入后实际队伍不被迟到删除通知清除");
            peers[1].Send(11, Build(w => { w.Write(peers[0].Id); w.Write((byte)0); w.Write(0u); }));
            var repeatedResponse = group.All(peers[1]);
            That(repeatedResponse[1].Any(packet => packet is { Kind: 1, Opcode: 11, Body: [1, ..] }) &&
                repeatedResponse.All(rows => OwnRosters(rows).Length == 0) &&
                repeatedResponse.SelectMany(rows => rows).All(packet => packet is not { Kind: 0, Opcode: 7 or 8 or 11 or 26 or 153 }),
                "已加入同队的重复接受不再重建成员、端点或主机");
            // 实际重新绑定验证原注册仍有效；WriteAsync成功本身不能证明旧Native租约活着。
            using var reboundAlpha = await NativeChannelTcpTests.Connect(ports[0]);
            using var reboundBeta = await NativeChannelTcpTests.Connect(ports[1]);
            await NativeChannelTcpTests.Send(reboundAlpha, tokens[0]);
            await NativeChannelTcpTests.Send(reboundBeta, tokens[1]);
            associated += 2;
            await NativeChannelTcpTests.Seen(fixture, "native_associated", associated);
            peers[0].Barrier(); peers[1].Barrier();
        }
    }

    static WirePacket[] OwnRosters(WirePacket[] rows) => rows.Where(packet => packet is { Kind: 0, Opcode: 9 } &&
        packet.Body.Length >= 11 && U16(packet.Body) is 1 or 2 && U16(packet.Body, 2) == 9999).ToArray();

    static void CheckExit(WirePacket[] rows, ushort command, ushort party, bool removed)
    {
        That(rows.Any(packet => packet.Kind == 1 && packet.Opcode == command && packet.Body is [1]) &&
            rows.Any(packet => packet is { Kind: 0, Opcode: 24 }), "退出真实提交并沿原命令ACK完成回城");
        That(OwnRosters(rows).Any(packet => U16(packet.Body, 4) == party && packet.Body[9] == 3) == removed,
            "按实际退出类型核对本人的原队伍删除，而非根据回城猜测解散");
    }

    static void CheckUpdated(WirePacket[][] batches, ushort party, TcpPeer[] peers, uint[] tokens, bool existing = false)
    {
        byte[] leaderRoster = OwnRosters(batches[0]).Single().Body;
        for (int member = 0; member < batches.Length; member++)
        {
            var rows = batches[member];
            var roster = OwnRosters(rows).Single();
            if (existing && member == 1)
            {
                Bytes(roster.Body, [2, 0, ..leaderRoster[2..9], 3, 0, ..leaderRoster[4..]],
                    "只给实际重新加入者发同帧清除旧目录记录及完整名册，ID、频道和稳定槽不变");
                That(rows.TakeWhile(packet => !ReferenceEquals(packet, roster)).All(packet =>
                        packet is not { Kind: 0, Opcode: 9 } || packet.Body.Length < 39 || U16(packet.Body, 2) != 1 || packet.Body[37] != 2),
                    "主动目录不得抢在正式入队前安装含自身的双人名册");
            }
            else
            {
                That(U16(roster.Body) == 1, "已有成员和新建队伍只收原单记录完整名册");
                CheckRoster(roster.Body, party, peers.Select(peer => peer.Id).ToArray(), membersOnly: false);
            }
            int at = Array.IndexOf(rows, roster);
            That(rows[..at].Count(packet => packet is { Kind: 0, Opcode: 2 }) >= 2 &&
                at > 1 && rows[at - 2] is { Kind: 0, Opcode: 153 } && rows[at - 1] is { Kind: 0, Opcode: 11 } &&
                at + 3 < rows.Length && rows[at + 1] is { Kind: 0, Opcode: 11 } &&
                rows[at + 2] is { Kind: 0, Opcode: 153 } && rows[at + 3] is { Kind: 0, Opcode: 26, Body: [0] },
                "初次或重入均保留Actor、实时、端点、完整名册、最终端点、实时及真实主机顺序");
            foreach (var packet in new[] { rows[at - 1], rows[at + 1] })
            {
                var body = packet.Body;
                That(body.Length == 45 && body[0] == 2, "两名真实报告者的NOTI11长度及记录数完整");
                for (int i = 0; i < peers.Length; i++)
                {
                    int row = 1 + i * 22;
                    That(U16(body, row) == peers[i].Id && U32(body, row + 2) == 0x0100007fu &&
                        U32(body, row + 6) == 0x0100007fu &&
                        BinaryPrimitives.ReadUInt16BigEndian(body.AsSpan(row + 10)) == 31000 + i &&
                        U32(body, row + 12) == tokens[i] && body[row + 16] == 5 &&
                        U32(body, row + 17) == 512 && body[row + 21] == 100,
                        "NOTI11逐字段匹配原CMD2的Actor、内外IP、网络序端口、实际登录token、NAT、MTU和百分比");
                }
            }
        }
    }

    static void CheckRoster(byte[] body, ushort party, ushort[] actors, bool membersOnly)
    {
        That(U16(body, 4) == party && body[9] == (membersOnly ? 2 : 0), "名册绑定准确队伍及完整或成员增量动作");
        using var reader = new BinaryReader(new MemoryStream(body));
        reader.BaseStream.Position = 11;
        if (!membersOnly)
        {
            That(reader.ReadByte() == 0, "完整名册设置前缀有效");
            if (reader.ReadByte() == 0) reader.ReadBytes(checked((int)reader.ReadUInt32()));
            That(reader.ReadBytes(24).Length == 24, "完整消费原设置块，成员偏移不依赖标题长度");
        }
        That(reader.ReadByte() == actors.Length, "实际名册只含当前真实成员");
        for (byte i = 0; i < actors.Length; i++)
        {
            That(reader.ReadByte() == i && reader.ReadUInt16() == actors[i], "原队长保持槽0，重入玩家恢复最小空槽1");
            Bytes(reader.ReadBytes(5), new byte[5], "成员保留字段不扩展");
        }
        That(reader.ReadByte() == 0, "没有附加跨服成员");
        var tail = reader.ReadBytes(8);
        That(tail.Length == 8 && tail[1] == 0 && reader.ReadByte() == 0 && reader.BaseStream.Position == body.Length,
            "队长尾部及空扩展完整消费，不遗留旧成员尾部");
    }
}
