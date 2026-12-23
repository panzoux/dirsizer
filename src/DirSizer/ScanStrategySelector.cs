static class ScanStrategySelector
{
    public static UnifiedScanResult Scan(string rootPath, UnifiedScanOptions options)
    {
        if (!options.RequireMft) return Scan(rootPath, options, CandidateStrategies(rootPath));
        var drive = DriveRoot.Validate(rootPath);
        if (!VolumeInfo.IsNtfs(drive)) throw new IOException("--mft requires an accessible NTFS drive root.");
        try { return new MftStrategy().Scan(drive, options); }
        catch (StrategyUnavailableException ex) when (ex.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 5 })
        {
            throw new UnauthorizedAccessException("MFT access denied. Run dirsizer from an elevated terminal.", ex);
        }
        catch (StrategyUnavailableException ex) { throw new IOException(ex.Message, ex); }
    }

    // Injectable strategy list, for self-tests only (see SelfTests.cs): lets a test drive the fallback chain
    // with fakes instead of real strategies, without changing the production entry point's signature.
    internal static UnifiedScanResult Scan(string rootPath, UnifiedScanOptions options, IScanStrategy[] strategies)
    {
        Exception? lastUnavailable = null;
        foreach (var strategy in strategies)
        {
            try
            {
                return strategy.Scan(rootPath, options);
            }
            catch (StrategyUnavailableException unavailable)
            {
                lastUnavailable = unavailable;
            }
        }
        // Unreachable in Step 1 (FileSystemStrategy never throws StrategyUnavailableException -- it has no
        // capability requirement), kept because Step 2/3 make it reachable and the shape should not change then.
        throw new InvalidOperationException("No scan strategy is available.", lastUnavailable);
    }

    static IScanStrategy[] CandidateStrategies(string rootPath)
    {
        string drive;
        try { drive = DriveRoot.Validate(rootPath); }
        catch (ArgumentException) { return [new FileSystemStrategy()]; }
        return VolumeInfo.IsNtfs(drive) ? [new MftStrategy(), new FsctlStrategy(), new FileSystemStrategy()] : [new FileSystemStrategy()];
    }
}
