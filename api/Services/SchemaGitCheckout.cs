namespace SqlDeploy.Api.Services;

internal sealed class SchemaGitCheckout : IDisposable
{
    private const string Prefix = "poll-";
    internal const string LeaseFile = "active.lock";
    internal const string DirectoryKey = "SchemaPolling:CheckoutDirectory";
    private readonly string _directory;
    private readonly FileStream _lease;
    private readonly ILogger _logger;

    public SchemaGitCheckout(IConfiguration configuration, ILogger logger)
    {
        var root = configuration[DirectoryKey];
        if (string.IsNullOrWhiteSpace(root)) throw new InvalidOperationException($"{DirectoryKey} must be configured.");
        _logger = logger;
        _directory = Path.Combine(Path.GetFullPath(root), Prefix + Guid.NewGuid().ToString("N"));
        WorkingDirectory = Path.Combine(_directory, "work");
        try
        {
            Directory.CreateDirectory(WorkingDirectory);
            _lease = new FileStream(Path.Combine(_directory, LeaseFile), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        catch { Delete(_directory, _logger); throw; }
    }

    public string WorkingDirectory { get; }

    public void Dispose()
    {
        _lease.Dispose();
        Delete(_directory, _logger);
    }

    public static void CleanAbandoned(IConfiguration configuration, ILogger logger)
    {
        var root = configuration[DirectoryKey];
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var directory in Directory.EnumerateDirectories(root, Prefix + "*", options))
            {
                if (!IsCheckoutName(Path.GetFileName(directory))) continue;
                // A checkout is disposable once its owner releases the lease, including after a crash.
                try
                {
                    using var lease = new FileStream(Path.Combine(directory, LeaseFile), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) { continue; } // Another worker is using it, or the directory has no lease.
                Delete(directory, logger);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not scan for abandoned schema polling checkouts ({ErrorType})", ex.GetType().Name);
        }
    }

    internal static bool IsCheckoutName(string name) =>
        name.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _);

    private static void Delete(string directory, ILogger logger)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Git may set read-only on its object files. Skip any links in the checkout.
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                foreach (var file in Directory.EnumerateFiles(directory, "*", options))
                {
                    var attributes = File.GetAttributes(file);
                    if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
            }
            Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Could not remove temporary schema polling checkout {Directory} ({ErrorType})", Path.GetFileName(directory), ex.GetType().Name);
        }
    }
}
