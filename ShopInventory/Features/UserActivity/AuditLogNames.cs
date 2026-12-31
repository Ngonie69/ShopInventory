using Microsoft.EntityFrameworkCore;
using ShopInventory.Data;

namespace ShopInventory.Features.UserActivity;

/// <summary>
/// Every username and every action in the audit log, read from their indexes.
/// </summary>
/// <remarks>
/// SELECT DISTINCT reads every row to find a few hundred names, and on the production log it took 47
/// seconds. These look up the smallest name, then the smallest after that one, and so on: one index
/// lookup for each name, however many rows have it. PostgreSQL does not do this for DISTINCT by itself.
/// </remarks>
internal static class AuditLogNames
{
    private const string Usernames =
        """
        WITH RECURSIVE names AS (
            SELECT MIN("Username") AS "Value" FROM "AuditLogs" WHERE "Username" > ''
            UNION ALL
            SELECT (SELECT MIN("Username") FROM "AuditLogs" WHERE "Username" > names."Value")
            FROM names WHERE names."Value" IS NOT NULL
        )
        SELECT "Value" FROM names WHERE "Value" IS NOT NULL ORDER BY "Value"
        """;

    private const string Actions =
        """
        WITH RECURSIVE names AS (
            SELECT MIN("Action") AS "Value" FROM "AuditLogs" WHERE "Action" > ''
            UNION ALL
            SELECT (SELECT MIN("Action") FROM "AuditLogs" WHERE "Action" > names."Value")
            FROM names WHERE names."Value" IS NOT NULL
        )
        SELECT "Value" FROM names WHERE "Value" IS NOT NULL ORDER BY "Value"
        """;

    public static Task<List<string>> ReadUsernamesAsync(ApplicationDbContext context, CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<string>(Usernames).ToListAsync(cancellationToken);

    public static Task<List<string>> ReadActionsAsync(ApplicationDbContext context, CancellationToken cancellationToken) =>
        context.Database.SqlQueryRaw<string>(Actions).ToListAsync(cancellationToken);
}
