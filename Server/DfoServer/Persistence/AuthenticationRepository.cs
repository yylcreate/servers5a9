using DfoServer.Game.Auth;
using System.Collections.Immutable;

namespace DfoServer.Persistence;

public sealed class AuthenticationRepository(string path) : IAccountCredentialStore
{
    readonly SqliteGameDatabase database = new(path);

    public AccountCredential? Find(string accountId)
    {
        using var db = database.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT salt,password_hash,iterations,disabled,revision FROM accounts WHERE account_id=$account";
        cmd.Parameters.AddWithValue("$account", accountId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;
        return new(new(((byte[])reader[0]).ToImmutableArray(), ((byte[])reader[1]).ToImmutableArray(), reader.GetInt32(2)),
            reader.GetInt32(3) != 0, reader.GetInt64(4));
    }

    public bool TryCreate(string accountId, PasswordCredential password)
    {
        using var db = database.Open();
        // 单语句写也要走写闸门：自动提交同样会占住 writer，绕过闸门就仍有撞锁的可能。
        using var write = db.BeginWrite("AuthenticationRepository.TryCreate");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        // 只忽略账号唯一键冲突，其他约束或 I/O 故障不能伪装成已有账号。
        cmd.CommandText = "INSERT INTO accounts(account_id,salt,password_hash,iterations) VALUES($account,$salt,$hash,$iterations) ON CONFLICT(account_id) DO NOTHING";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$salt", password.Salt.ToArray());
        cmd.Parameters.AddWithValue("$hash", password.Hash.ToArray());
        cmd.Parameters.AddWithValue("$iterations", password.Iterations);
        bool created = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return created;
    }

    public bool SetDisabled(string accountId, bool disabled)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("AuthenticationRepository.SetDisabled");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE accounts SET disabled=$disabled,revision=revision+1 WHERE account_id=$account AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=$account)";
        cmd.Parameters.AddWithValue("$disabled", disabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$account", accountId);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    internal bool TryUpdate(string accountId, long expectedRevision, PasswordCredential? password, bool? disabled)
    {
        if ((password is null) == (disabled is null)) throw new ArgumentException("账号操作必须明确修改密码或状态之一");
        using var db = database.Open();
        using var write = db.BeginWrite("AuthenticationRepository.TryUpdate");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = password is not null
            ? "UPDATE accounts SET salt=$salt,password_hash=$hash,iterations=$iterations,revision=revision+1 WHERE account_id=$account AND revision=$revision AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=$account)"
            : "UPDATE accounts SET disabled=$disabled,revision=revision+1 WHERE account_id=$account AND revision=$revision AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=$account)";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$revision", expectedRevision);
        if (password is not null)
        {
            cmd.Parameters.AddWithValue("$salt", password.Salt.ToArray());
            cmd.Parameters.AddWithValue("$hash", password.Hash.ToArray());
            cmd.Parameters.AddWithValue("$iterations", password.Iterations);
        }
        else cmd.Parameters.AddWithValue("$disabled", disabled == true ? 1 : 0);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }

    internal bool TryRetire(string accountId, long expectedRevision)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("AuthenticationRepository.TryRetire");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        // 保留主键和历史外键，避免登录自动注册时重用已有账号身份。
        cmd.CommandText = """
            UPDATE accounts SET disabled=1,revision=revision+1
            WHERE account_id=$account AND revision=$revision AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=$account)
              AND NOT EXISTS (SELECT 1 FROM characters WHERE account=$account)
            """;
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$revision", expectedRevision);
        bool changed = cmd.ExecuteNonQuery() == 1;
        if (changed)
        {
            cmd.CommandText = "INSERT INTO retired_accounts(account_id) VALUES($account)";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return changed;
    }

    internal bool TryUpdate(string accountId, long expectedRevision, PasswordCredential? password, bool? disabled)
    {
        if ((password is null) == (disabled is null)) throw new ArgumentException("账号操作必须明确修改密码或状态之一");
        using var db = database.Open();
        using var write = db.BeginWrite("AuthenticationRepository.TryUpdate");
        using var cmd = db.CreateCommand();
        cmd.Transaction = write.Transaction;
        cmd.CommandText = password is not null
            ? "UPDATE accounts SET salt=$salt,password_hash=$hash,iterations=$iterations,revision=revision+1 WHERE account_id=$account AND revision=$revision"
            : "UPDATE accounts SET disabled=$disabled,revision=revision+1 WHERE account_id=$account AND revision=$revision";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$revision", expectedRevision);
        if (password is not null)
        {
            cmd.Parameters.AddWithValue("$salt", password.Salt.ToArray());
            cmd.Parameters.AddWithValue("$hash", password.Hash.ToArray());
            cmd.Parameters.AddWithValue("$iterations", password.Iterations);
        }
        else cmd.Parameters.AddWithValue("$disabled", disabled == true ? 1 : 0);
        bool changed = cmd.ExecuteNonQuery() == 1;
        write.Transaction.Commit();
        return changed;
    }

    public bool ChangePassword(string accountId, PasswordCredential password)
    {
        using var db = database.Open();
        using var write = db.BeginWrite("AuthenticationRepository.ChangePassword");
        using var tx = write.Transaction;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE accounts SET salt=$salt,password_hash=$hash,iterations=$iterations,revision=revision+1 WHERE account_id=$account AND NOT EXISTS (SELECT 1 FROM retired_accounts WHERE account_id=$account)";
        cmd.Parameters.AddWithValue("$salt", password.Salt.ToArray());
        cmd.Parameters.AddWithValue("$hash", password.Hash.ToArray());
        cmd.Parameters.AddWithValue("$iterations", password.Iterations);
        cmd.Parameters.AddWithValue("$account", accountId);
        bool changed = cmd.ExecuteNonQuery() == 1;
        tx.Commit();
        return changed;
    }
}
