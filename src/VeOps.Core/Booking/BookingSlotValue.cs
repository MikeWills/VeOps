using System.Globalization;

namespace VeOps.Core.Booking;

/// <summary>
/// What one offered time looks like in the public booking form's checkbox value: its UTC start, and —
/// for an in-person time — <c>|</c> and the saved location's id. An online time is the bare start,
/// the form's original value, so a page opened before this existed still posts something valid.
/// The server never trusts it: <see cref="BookingRequestService"/> recomputes every time and place.
/// </summary>
public static class BookingSlotValue
{
    public static string Format(DateTime startUtc, int? locationId)
    {
        var start = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc).ToString("o", CultureInfo.InvariantCulture);
        return locationId is { } id ? $"{start}|{id.ToString(CultureInfo.InvariantCulture)}" : start;
    }

    public static bool TryParse(string? raw, out DateTime startUtc, out int? locationId)
    {
        startUtc = default;
        locationId = null;
        var parts = (raw ?? string.Empty).Split('|');
        if (parts.Length > 2 || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out startUtc))
        {
            return false;
        }

        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                return false;
            }

            locationId = id;
        }

        return true;
    }
}
