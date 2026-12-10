namespace VeOps.Core.Entities;

/// <summary>
/// The one definition of "find a candidate by what someone tells you": part of a name or an email
/// address, or part of an FRN. A candidate has no phone number stored, so there is nothing to search
/// there. A blank search matches nobody, so an empty box can never list everyone by accident. A purged
/// candidate has no name, email or FRN left and so is never a match.
/// </summary>
public static class CandidateSearch
{
    public static IQueryable<Candidate> MatchingSearch(this IQueryable<Candidate> candidates, string? term)
    {
        var text = term?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
        {
            return candidates.Where(_ => false);
        }

        // An FRN is digits only, so a term made of digits and separators ("003-123-4567") is also tried as one.
        var digits = text.All(ch => char.IsDigit(ch) || ch is '-' or ' ' or '.')
            ? new string([.. text.Where(char.IsDigit)])
            : string.Empty;

        return digits.Length > 0
            ? candidates.Where(c => (c.Name != null && c.Name.ToLower().Contains(text))
                || (c.Email != null && c.Email.ToLower().Contains(text))
                || (c.Frn != null && c.Frn.Contains(digits)))
            : candidates.Where(c => (c.Name != null && c.Name.ToLower().Contains(text))
                || (c.Email != null && c.Email.ToLower().Contains(text)));
    }
}
