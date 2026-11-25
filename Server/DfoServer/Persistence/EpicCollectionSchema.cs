namespace DfoServer.Persistence;

internal static class EpicCollectionSchema
{
    internal const string Definition = """
        CREATE TABLE IF NOT EXISTS account_epic_collection (
            account TEXT NOT NULL,
            item_id INTEGER NOT NULL CHECK(item_id>0),
            acquired_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
            PRIMARY KEY(account,item_id)
        ) STRICT;
        """;
}
