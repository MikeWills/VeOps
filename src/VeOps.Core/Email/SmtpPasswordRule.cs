namespace VeOps.Core.Email;

/// <summary>What to do with the stored mail password when SMTP settings are saved with the password box blank.</summary>
public enum BlankSmtpPassword
{
    /// <summary>Same login as before, so the stored password still belongs to it.</summary>
    Keep,

    /// <summary>Email is being turned off, so there is nothing left for the password to belong to.</summary>
    Forget,

    /// <summary>A different login needs its own password; refuse the save.</summary>
    Required
}

/// <summary>
/// A stored mail password belongs to the server, port and username it was entered for. The settings
/// screens never show it, so keeping it when those change would let an admin point the host at their
/// own server and be sent a secret they cannot otherwise read. Both the team and the system email
/// screens go through here.
/// </summary>
public static class SmtpPasswordRule
{
    public static BlankSmtpPassword WhenLeftBlank(
        string? storedHost, int? storedPort, string? storedUsername, string? storedPassword,
        string? newHost, int? newPort, string? newUsername)
    {
        // Forgotten, not kept for later: otherwise blanking the server, saving, and then entering a
        // different one would carry the password across in two steps.
        if (string.IsNullOrWhiteSpace(newHost) || string.IsNullOrWhiteSpace(newUsername))
        {
            return BlankSmtpPassword.Forget;
        }

        // 587 is what a blank port means when sending (see ToEmailCredentials).
        var sameLogin =
            string.Equals(storedHost?.Trim(), newHost.Trim(), StringComparison.OrdinalIgnoreCase)
            && (storedPort ?? 587) == (newPort ?? 587)
            && string.Equals(storedUsername?.Trim(), newUsername.Trim(), StringComparison.Ordinal);

        return sameLogin || string.IsNullOrEmpty(storedPassword) ? BlankSmtpPassword.Keep : BlankSmtpPassword.Required;
    }
}
