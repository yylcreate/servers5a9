using System.Collections.Immutable;
using System.Globalization;
using DfoServer.Game.Settings;

namespace DfoServer.Development;

internal sealed partial record DevelopmentRequest
{
    internal AccountSupportSelection? AccountSupportChange()
    {
        if (Args.IsDefault || Args.Length is not (0 or 2))
            throw new InvalidDataException("用法：account-support | account-support <版本> <角色ID逗号列表|off>");
        if (Args.IsEmpty) return null;
        if (!long.TryParse(Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out long revision) || revision < 0)
            throw new InvalidDataException("账号支援配置版本无效");
        ImmutableArray<ushort> ids = [];
        if (Args[1] != "off")
        {
            string[] tokens = Args[1].Split(',');
            if (tokens.Length is < 1 or > 3) throw new InvalidDataException("最多选择三个小号支援兵");
            var builder = ImmutableArray.CreateBuilder<ushort>(tokens.Length);
            foreach (string token in tokens)
            {
                if (!ushort.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ushort id) || id == 0)
                    throw new InvalidDataException("账号支援必须使用非零真实角色ID");
                builder.Add(id);
            }
            ids = builder.MoveToImmutable();
        }
        var change = new AccountSupportSelection(revision, ids);
        AccountSupportSelection.Validate(change);
        return change;
    }
}
