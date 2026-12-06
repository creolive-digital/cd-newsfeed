using Microsoft.Extensions.Options;
using WTelegram;

namespace cd_newsfeed.Services;

// Shared by the web process and the setup command. The OS releases the owner lock on exit.
public sealed class TelegramSession : IDisposable
{
    private readonly FileStream _owner;
    public Client Client { get; }

    public TelegramSession(TelegramOptions options, IHostEnvironment environment, bool interactive)
    {
        if (options.ApiId <= 0 || string.IsNullOrWhiteSpace(options.ApiHash) || string.IsNullOrWhiteSpace(options.PhoneNumber))
            throw new InvalidOperationException("Configure Telegram API ID, API hash and phone number in the server secret store.");
        var sessionPath = Path.GetFullPath(options.SessionPath, environment.ContentRootPath);
        if (!interactive && (!File.Exists(sessionPath) || new FileInfo(sessionPath).Length == 0))
            throw new TelegramAuthenticationRequiredException();
        var webRoot = Path.GetFullPath(Path.Combine(environment.ContentRootPath, "wwwroot")) + Path.DirectorySeparatorChar;
        if (sessionPath.StartsWith(webRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Telegram sessions must be outside wwwroot.");
        var directory = Path.GetDirectoryName(sessionPath)!;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else RestrictWindowsDirectory(directory);
        _owner = new FileStream(sessionPath + ".owner.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Precreate with private permissions before WTelegram opens the encrypted session.
            if (!File.Exists(sessionPath))
            {
                var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using var file = new FileStream(sessionPath, fileOptions);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(sessionPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            else RestrictWindowsFile(sessionPath);
            // Library diagnostics can contain account metadata. Never forward them to application logs.
            Helpers.Log = (_, _) => { };
            Client = new Client(key => key switch
            {
                "api_id" => options.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "api_hash" => options.ApiHash,
                "phone_number" => options.PhoneNumber,
                "session_pathname" => sessionPath,
                "verification_code" or "password" => interactive ? ReadSecret(key == "password" ? "Two-step verification password: " : "Verification code: ") : throw new TelegramAuthenticationRequiredException(),
                "first_name" or "last_name" => throw new InvalidOperationException("Register the dedicated account in the official Telegram app first."),
                _ => null
            });
            Client.FloodRetryThreshold = 0;
        }
        catch { _owner.Dispose(); throw; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RestrictWindowsDirectory(string path)
    {
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("A service identity is required for Telegram session storage.");
        var acl = new System.Security.AccessControl.DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Allow));
        System.IO.FileSystemAclExtensions.SetAccessControl(new DirectoryInfo(path), acl);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void RestrictWindowsFile(string path)
    {
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("A service identity is required for Telegram session storage.");
        var acl = new System.Security.AccessControl.FileSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(identity,
            System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        System.IO.FileSystemAclExtensions.SetAccessControl(new FileInfo(path), acl);
    }

    private static string ReadSecret(string prompt)
    {
        if (Console.IsInputRedirected) throw new InvalidOperationException("Authentication requires an interactive terminal.");
        Console.Write(prompt);
        var value = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return value.ToString(); }
            if (key.Key == ConsoleKey.Backspace) { if (value.Length > 0) value.Length--; }
            else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        }
    }

    public void Dispose() { Client.Dispose(); _owner.Dispose(); }

    public static async Task<int> AuthenticateAsync(TelegramOptions options, IHostEnvironment environment)
    {
        try
        {
            using var session = new TelegramSession(options, environment, interactive: true);
            await session.Client.LoginUserIfNeeded();
            Console.WriteLine("Telegram session authenticated and saved. Start the application with the same session path and service identity.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex is IOException ? "Session is unavailable or owned by another process. Stop the web service before authentication." :
                "Authentication failed. Check server configuration, code validity and Telegram account access. No credentials were logged.");
            return 1;
        }
    }
}
