using Microsoft.Data.Sqlite;

namespace DfoServer.Persistence;

internal static class AuctionGoldSchema
{
    internal const string Definition = """
        CREATE TABLE auction_gold_deliveries(
            source_key TEXT PRIMARY KEY,
            recipient_id INTEGER NOT NULL,
            recipient_account TEXT NOT NULL,
            total_gold INTEGER NOT NULL CHECK(total_gold BETWEEN 1 AND 2147483647),
            claimed_gold INTEGER NOT NULL DEFAULT 0 CHECK(claimed_gold>=0),
            pending_gold INTEGER NOT NULL CHECK(pending_gold BETWEEN 0 AND 2147483647),
            remaining_gold INTEGER NOT NULL CHECK(remaining_gold>=0),
            voided_gold INTEGER NOT NULL DEFAULT 0 CHECK(voided_gold>=0),
            active_mail_id INTEGER UNIQUE REFERENCES mailbox_messages(mail_id) DEFERRABLE INITIALLY DEFERRED,
            revision INTEGER NOT NULL DEFAULT 0 CHECK(revision>=0),
            FOREIGN KEY(recipient_id,recipient_account) REFERENCES characters(id,account) ON DELETE CASCADE,
            CHECK(total_gold=claimed_gold+pending_gold+remaining_gold+voided_gold),
            CHECK((pending_gold>0 AND active_mail_id IS NOT NULL) OR
                  (pending_gold=0 AND remaining_gold=0 AND active_mail_id IS NULL))
        )
        """;
    internal const string RecipientIndex = "CREATE INDEX auction_gold_deliveries_recipient ON auction_gold_deliveries(recipient_id,recipient_account)";

    internal static void Upgrade(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            ALTER TABLE auction_listings ADD COLUMN custody_source INTEGER NOT NULL DEFAULT 0 CHECK(custody_source IN (0,1));
            ALTER TABLE auction_listings ADD COLUMN price_currency INTEGER NOT NULL DEFAULT 0 CHECK(price_currency=custody_source);
            """ + Definition + ";" + RecipientIndex;
        command.ExecuteNonQuery();
    }
}
