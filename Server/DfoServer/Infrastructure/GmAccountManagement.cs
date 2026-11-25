using System.Security.Cryptography;
using System.Text;
using DfoServer.Game.Accounts;
using DfoServer.Game.Auth;
using DfoServer.Persistence;

namespace DfoServer.Infrastructure;

// 凭据派生在锁外完成；修改时持拒绝接管的账号租约，并在存储事务内复验版本。
internal sealed class GmAccountManagement(AuthenticationRepository repository, AccountOwners owners)
{
    readonly AuthenticationService authentication = new(repository);

    internal object Write(string operation, string account, string? password, long expectedRevision, bool? disabled)
    {
        account = (account ?? "").Trim().ToLowerInvariant();
        if (!LoginCredentials.IsAccount(account)) throw new ArgumentException("账号应为1至30位字母、数字、下划线或短横线");
        if (operation is not ("register" or "password" or "status" or "delete")) throw new ArgumentException("未知账号操作");
        if (operation != "register" && expectedRevision < 0) throw new ArgumentException("账号版本无效，请重新读取");
        if (operation == "status" && disabled is null) throw new ArgumentException("请明确账号启用状态");
        PasswordCredential? credential = null;
        if (operation is "register" or "password")
        {
            if (string.IsNullOrEmpty(password) || password.Length > 256) throw new ArgumentException("密码应为1至256个字符");
            var digest = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();
            credential = authentication.CreateCredential(digest);
        }
        if (!owners.TryAcquire(account, static () => { }, DuplicateLoginPolicy.Reject, out var lease, out _))
            throw new InvalidOperationException("账号在线或正在处理其他操作，请退出账号后重新读取");
        using (lease)
        {
            return lease!.Execute(() =>
            {
                if (operation == "delete")
                {
                    if (!repository.TryRetire(account, expectedRevision))
                        throw new InvalidOperationException("账号仍有角色、已注销或版本已变化，请重新读取");
                    return (object)new { account, deleted = true, message = "账号已删除" };
                }
                bool changed = operation == "register" ? repository.TryCreate(account, credential!)
                    : repository.TryUpdate(account, expectedRevision, credential, operation == "status" ? disabled : null);
                if (!changed) throw new InvalidOperationException(operation == "register"
                    ? "账号已存在，未覆盖密码、状态或存档" : "账号版本已改变或账号不存在，请重新读取");
                var actual = repository.Find(account) ?? throw new InvalidOperationException("账号修改已提交，回读未确认，请重新读取");
                return (object)new { account, revision = actual.Revision, disabled = actual.Disabled,
                    message = operation == "register" ? "账号已注册" : operation == "password" ? "密码已更新，下次登录使用新密码" : actual.Disabled ? "账号已禁用，角色存档保留" : "账号已启用" };
            });
        }
    }
}
