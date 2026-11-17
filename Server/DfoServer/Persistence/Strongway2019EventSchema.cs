namespace DfoServer.Persistence;

internal static class Strongway2019EventSchema
{
    internal const string Table = "account_strongway2019_event_claims";
    // 账号资格不引用领取角色；删除角色不能重置累计领奖资格。
    internal const string Definition = """
        CREATE TABLE account_strongway2019_event_claims(
          account TEXT NOT NULL,
          spec_id INTEGER NOT NULL CHECK(typeof(spec_id)='integer' AND spec_id BETWEEN 0 AND 4),
          period INTEGER NOT NULL CHECK(typeof(period)='integer' AND period>=0),
          character_id INTEGER NOT NULL CHECK(character_id BETWEEN 1 AND 65535),
          claimed_at INTEGER NOT NULL CHECK(claimed_at>=0),
          mail_id INTEGER NOT NULL CHECK(mail_id>0),
          PRIMARY KEY(account,spec_id,period),
          CHECK((spec_id<2 AND period>0) OR (spec_id>=2 AND period=0))
        );
        """;
}
