using System.Text.RegularExpressions;

namespace OmlCli.Upskill;

// What `oml upskill collect` writes or prints of a person's history passes through here first: keys, tokens, passwords
// and card numbers (the secret check of oml memory), then the other things a session log holds that should not travel
// into a notes file: connection strings, email addresses, server names, the user's folder name, addresses, secrets set
// as NAME=value or given as a --password style option. Deterministic, no model, no network. Text that cannot be
// scanned within its time limit is replaced whole (fail closed).
static class UpskillRedact
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);
    const RegexOptions O = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    static readonly (Regex Rx, string With)[] Rules =
    [
        (
            new(
                @"\b(?:server|data source|host|initial catalog|user id|uid)\s*=[^;\r\n""']*;(?:\s*[A-Za-z ]{2,30}=[^;\r\n""']*;?)+",
                O, Limit), "[connection string]"),
        (new(@"\bAuthorization:\s*\S+(?:\s+\S+)?", O, Limit), "Authorization: [REDACTED]"),
        (
            new(
                @"\b([A-Z0-9_]*(?:TOKEN|SECRET|PASSWORD|PASSWD|PWD|API_?KEY|ACCESS_?KEY)[A-Z0-9_]*)\s*=\s*(?:""[^""]*""|'[^']*'|\S+)",
                O, Limit), "$1=[REDACTED]"),
        (new(@"\b(OML_[A-Z0-9_]*URL)\s*=\s*(?:""[^""]*""|'[^']*'|\S+)", O, Limit), "$1=[REDACTED]"),
        (new(@"(--?(?:password|passwd|pwd|token|secret|api-?key)\s+)(?:""[^""]*""|'[^']*'|\S+)", O, Limit),
            "$1[REDACTED]"),
        // user:password of curl and the like: -u user:pass, --user=user:pass, -uuser:pass, and the whole pair quoted
        // ("user:pass", 'user:pass').
        (
            new(
                @"((?<![\w-])-u(?=[^\s=-])|(?<![\w-])--?(?:u|user|proxy-user)(?:\s+|=))(?:""[^""]*:[^""]*""|'[^']*:[^']*'|(?:""[^"":]*""|'[^':]*'|[^\s:""']+):(?:""[^""]*""|'[^']*'|\S+))",
                O, Limit), "$1[REDACTED]"),
        // -pSECRET of the MySQL family only (-p with a space asks for the password); -p is case-sensitive (-P is the
        // port).
        (
            new(
                @"(\b(?:mysql|mysqldump|mysqladmin|mysqlcheck|mysqlimport|mariadb|mariadb-dump)(?:\.exe)?\b[^|;&\r\n]*?(?-i:\s-p))(?=[^\s-])(?:""[^""]*""|'[^']*'|\S+)",
                O, Limit), "$1[REDACTED]"),
        (new(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}", O, Limit), "[email]"),
        (new(@"\b(https?://)(?!localhost\b|127\.0\.0\.1\b|\[::1\])[A-Za-z0-9.-]+", O, Limit), "$1[host]"),
        (new(@"\\\\[^\\/\s""']+\\", O, Limit), @"\\[server]\"),
        (new(@"([A-Za-z]:[\\/]Users[\\/])[^\\/\s""':*?<>|]+", O, Limit), "$1[user]"),
        (new(@"(/(?:Users|home)/)[^/\s""':*?<>|]+", O, Limit), "$1[user]"),
        (new(@"\b(?!127\.0\.0\.1\b|0\.0\.0\.0\b)(?:\d{1,3}\.){3}\d{1,3}\b", O, Limit), "[ip]"),
    ];

    // net use [device] \\server\share [password | *] [/user:name] ...: the password is any bare word that is not the
    // device (X: or *), a UNC path or a /switch, wherever it stands (before or after /user:, with or without a drive
    // letter).
    static readonly Regex NetUse = new(@"(\bnet\s+use\b)([^|;&\r\n]*)", O, Limit);
    static readonly Regex NetUseToken = new(@"""[^""]*""|'[^']*'|\S+", O, Limit);
    static readonly Regex DriveLetter = new(@"^[A-Za-z]:$", O, Limit);

    static string NetUsePasswords(string text) => NetUse.Replace(text, m =>
        m.Groups[1].Value + NetUseToken.Replace(m.Groups[2].Value, t =>
        {
            var w = t.Value.Trim('"', '\'');
            var keep = w.Length == 0 || w[0] is '/' or '*' || w.StartsWith(@"\\", StringComparison.Ordinal)
                || w.StartsWith("//", StringComparison.Ordinal) || DriveLetter.IsMatch(w) || w == "[REDACTED]";
            return keep ? t.Value : "[REDACTED]";
        }));

    public static string Text(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        try
        {
            var masked = NetUsePasswords(MemorySecrets.Mask(text));
            foreach (var (rx, with) in Rules) masked = rx.Replace(masked, with);
            return masked;
        }
        catch (RegexMatchTimeoutException) { return "[REDACTED]"; }
    }
}
