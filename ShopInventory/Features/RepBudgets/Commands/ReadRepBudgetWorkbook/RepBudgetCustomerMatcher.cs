using System.Text.RegularExpressions;

namespace ShopInventory.Features.RepBudgets.Commands.ReadRepBudgetWorkbook;

/// <summary>A SAP customer that may be the store a budget workbook names.</summary>
/// <param name="Score">How much of the store's name the customer's covers, 0 to 1.</param>
/// <param name="Rank">The score with the chain's words and the customer's other words weighed in: what the candidates are ordered by.</param>
public sealed record RepBudgetCustomerCandidate(string CardCode, string CardName, decimal Score, decimal Rank);

/// <summary>
/// Finds the SAP customers a budget workbook's store name may be: every word of the store's name in the
/// customer's, the chain's own words breaking a tie — "Mutare" in the Spar workbook is SPAR MUTARE before
/// TM MUTARE.
/// </summary>
/// <remarks>
/// A word of four letters or more matches a customer's word it begins, or that begins it, so "Whiteclif"
/// finds "Whitecliff". Only a match that covers every word of the store's name, and is clearly ahead of
/// the next one, is put forward as the store's customer; the rest are offered for a person to choose from.
/// </remarks>
public static class RepBudgetCustomerMatcher
{
    /// <summary>The score from which the best candidate is put forward, when no other is as good.</summary>
    public const decimal SuggestFrom = 0.9m;

    public static List<RepBudgetCustomerCandidate> Candidates(
        string label, string? chainName, IReadOnlyList<RepBudgetCustomer> customers, int take = 3)
    {
        var words = Words(label);
        if (words.Count == 0)
        {
            return [];
        }

        var chainWords = Words(chainName).Except(words, StringComparer.Ordinal).ToList();
        var whole = string.Concat(words);

        return customers
            .Select(customer =>
            {
                var theirs = Words(customer.CardName);
                if (theirs.Count == 0)
                {
                    return null;
                }

                var covered = words.Count(word => theirs.Any(their => Same(word, their)));
                if (covered == 0)
                {
                    return null;
                }

                decimal score = (decimal)covered / words.Count;
                if (covered == words.Count && string.Concat(theirs).Contains(whole, StringComparison.Ordinal))
                {
                    score = 1m;
                }

                var extra = theirs.Count(their => !words.Any(word => Same(word, their)) && !chainWords.Any(word => Same(word, their)));
                var chainCovered = chainWords.Count(word => theirs.Any(their => Same(word, their)));
                var ranking = score
                    + (chainWords.Count == 0 ? 0m : 0.05m * chainCovered / chainWords.Count)
                    - 0.01m * Math.Min(extra, 5);

                return new { customer, score, ranking };
            })
            .Where(match => match is not null && match.score >= 0.5m)
            .OrderByDescending(match => match!.ranking)
            .ThenBy(match => match!.customer.CardCode, StringComparer.Ordinal)
            .Take(take)
            .Select(match => new RepBudgetCustomerCandidate(match!.customer.CardCode, match.customer.CardName, Math.Round(match.score, 2), Math.Round(match.ranking, 3)))
            .ToList();
    }

    /// <summary>The candidate to put forward as the store's customer, or none when no match is clear.</summary>
    public static RepBudgetCustomerCandidate? Suggestion(IReadOnlyList<RepBudgetCustomerCandidate> candidates) =>
        candidates.Count > 0
        && candidates[0].Score >= SuggestFrom
        && (candidates.Count == 1 || candidates[0].Rank - candidates[1].Rank >= 0.02m)
            ? candidates[0]
            : null;

    private static List<string> Words(string? text) =>
        Regex.Split((text ?? string.Empty).Replace('\u00A0', ' ').ToLowerInvariant(), "[^a-z0-9]+")
            .Where(word => word.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private static bool Same(string word, string their) =>
        word == their
        || (word.Length >= 4 && their.Length >= 4 && (their.StartsWith(word, StringComparison.Ordinal) || word.StartsWith(their, StringComparison.Ordinal)));
}
