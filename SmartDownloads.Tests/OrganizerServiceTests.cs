using Xunit;

namespace SmartDownloads.Tests;

public sealed class OrganizerServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _downloadsDir;
    private readonly string _rulesPath;
    private readonly string _logPath;

    public OrganizerServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SmartDownloadsTests_" + Guid.NewGuid().ToString("N"));
        _downloadsDir = Path.Combine(_tempRoot, "Downloads");
        _rulesPath = Path.Combine(_tempRoot, "rules.json");
        _logPath = Path.Combine(_tempRoot, "organizer.log");
        Directory.CreateDirectory(_downloadsDir);
    }

    private OrganizerService CreateService(string? rulesJson = null)
    {
        if (rulesJson is not null)
        {
            File.WriteAllText(_rulesPath, rulesJson);
        }

        return new OrganizerService(_downloadsDir, _rulesPath, _logPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void IsPathStrictlyInsideDownloads_ValidatesContainmentAndBlocksAttacks()
    {
        using OrganizerService svc = CreateService();

        // Valid paths strictly inside Downloads
        Assert.True(svc.IsPathStrictlyInsideDownloads(Path.Combine(_downloadsDir, "invoice.pdf")));
        Assert.True(svc.IsPathStrictlyInsideDownloads(Path.Combine(_downloadsDir, "Screenshots", "2026-12", "shot.png")));

        // Root Downloads directory itself (with and without trailing separator) must be rejected
        Assert.False(svc.IsPathStrictlyInsideDownloads(_downloadsDir));
        Assert.False(svc.IsPathStrictlyInsideDownloads(_downloadsDir + Path.DirectorySeparatorChar));

        // Parent traversal (..) escaping Downloads must be rejected
        Assert.False(svc.IsPathStrictlyInsideDownloads(Path.Combine(_downloadsDir, "..", "secret.txt")));
        Assert.False(svc.IsPathStrictlyInsideDownloads(Path.Combine(_downloadsDir, "Documents", "..", "..", "evil.exe")));

        // Prefix-collision sibling directory (Downloads2) must be rejected
        string siblingDir = Path.Combine(_tempRoot, "Downloads2");
        Assert.False(svc.IsPathStrictlyInsideDownloads(Path.Combine(siblingDir, "file.pdf")));

        // Empty / whitespace must be rejected
        Assert.False(svc.IsPathStrictlyInsideDownloads(string.Empty));
        Assert.False(svc.IsPathStrictlyInsideDownloads("   "));
    }

    [Fact]
    public void ResolveTargetFolder_EnforcesStrictPriority_IgnoreOverPatternsOverExtensions()
    {
        const string rulesJson = """
        {
          "ignore": ["*_KEEP.*", "*.iso"],
          "patterns": {
            "Screenshot*": "Screenshots"
          },
          "Images": [".png", ".jpg"],
          "Documents": [".pdf"],
          "Archives": [".iso", ".zip"]
        }
        """;

        using OrganizerService svc = CreateService(rulesJson);

        // Ignore beats both patterns and extensions
        Assert.Null(svc.ResolveTargetFolder("Screenshot_KEEP.png"));
        Assert.Null(svc.ResolveTargetFolder("report_KEEP.pdf"));
        Assert.Null(svc.ResolveTargetFolder("ubuntu-24.04.iso"));

        // Pattern beats extension
        Assert.Equal("Screenshots", svc.ResolveTargetFolder("Screenshot 2026-12-01.png"));

        // Extension applies when neither ignore nor pattern matches
        Assert.Equal("Images", svc.ResolveTargetFolder("vacation.png"));
        Assert.Equal("Documents", svc.ResolveTargetFolder("contract.pdf"));
        Assert.Equal("Archives", svc.ResolveTargetFolder("bundle.zip"));

        // Unmapped extension returns null
        Assert.Null(svc.ResolveTargetFolder("notes.unknown"));
    }

    [Fact]
    public async Task DynamicDateTokens_ExpandCorrectlyAndRejectInvalidSegments()
    {
        const string rulesJson = """
        {
          "patterns": {
            "Screenshot*": "Screenshots/{YYYY-MM}",
            "Daily*": "Logs/{YYYY}/{YYYY-MM-DD}",
            "EvilTraversal*": "../Outside/{YYYY}",
            "EvilRooted*": "/Absolute/Path",
            "EvilColon*": "Bad:Folder/{YYYY}"
          },
          "Documents/{YYYY}": [".pdf"]
        }
        """;

        using OrganizerService svc = CreateService(rulesJson);
        var fixedDate = new DateTime(2025, 7, 4, 10, 30, 0);

        Assert.Equal("Screenshots/2025-07", svc.ResolveTargetFolder("Screenshot_1.png", fixedDate));
        Assert.Equal("Logs/2025/2025-07-04", svc.ResolveTargetFolder("Daily_report.txt", fixedDate));
        Assert.Equal("Documents/2025", svc.ResolveTargetFolder("statement.pdf", fixedDate));

        // Invalid/malicious rule folder templates must be rejected during load
        Assert.Null(svc.ResolveTargetFolder("EvilTraversal.txt", fixedDate));
        Assert.Null(svc.ResolveTargetFolder("EvilRooted.txt", fixedDate));
        Assert.Null(svc.ResolveTargetFolder("EvilColon.txt", fixedDate));

        // End-to-end move verifies intermediate directories are created safely using LastWriteTime
        string shotPath = Path.Combine(_downloadsDir, "Screenshot_work.png");
        File.WriteAllText(shotPath, "png-bytes");
        File.SetLastWriteTime(shotPath, fixedDate);

        int moved = await svc.OrganizeNowAsync();
        Assert.Equal(1, moved);

        string expectedDest = Path.Combine(_downloadsDir, "Screenshots", "2025-07", "Screenshot_work.png");
        Assert.True(File.Exists(expectedDest));
        Assert.False(File.Exists(shotPath));
        Assert.Equal("Screenshots/2025-07", svc.GetHistory()[0].FolderName);
    }

    [Fact]
    public async Task OrganizeNowAsync_AppendsNumericSuffixesWithoutOverwriting()
    {
        using OrganizerService svc = CreateService();

        // First move -> file.pdf
        string filePath = Path.Combine(_downloadsDir, "file.pdf");
        File.WriteAllText(filePath, "first-version");
        Assert.Equal(1, await svc.OrganizeNowAsync());

        // Second move -> file (1).pdf
        File.WriteAllText(filePath, "second-version");
        Assert.Equal(1, await svc.OrganizeNowAsync());

        // Third move -> file (2).pdf
        File.WriteAllText(filePath, "third-version");
        Assert.Equal(1, await svc.OrganizeNowAsync());

        string docsDir = Path.Combine(_downloadsDir, "Documents");
        Assert.Equal("first-version", File.ReadAllText(Path.Combine(docsDir, "file.pdf")));
        Assert.Equal("second-version", File.ReadAllText(Path.Combine(docsDir, "file (1).pdf")));
        Assert.Equal("third-version", File.ReadAllText(Path.Combine(docsDir, "file (2).pdf")));
    }

    [Fact]
    public void MalformedRulesJsonReload_RetainsLastValidRulesetAndSurfacesError()
    {
        const string validRules = """
        {
          "Documents": [".pdf"],
          "Images": [".png"]
        }
        """;

        using OrganizerService svc = CreateService(validRules);
        Assert.Null(svc.LastRulesError);
        Assert.Equal("Documents", svc.ResolveTargetFolder("a.pdf"));

        // Corrupt rules.json with malformed syntax
        File.WriteAllText(_rulesPath, "{ \"Documents\": [ \".pdf\" ");
        bool ok = svc.ReloadRules(out _);

        Assert.False(ok);
        Assert.NotNull(svc.LastRulesError);

        // Previous valid ruleset remains intact in memory
        Assert.Equal("Documents", svc.ResolveTargetFolder("a.pdf"));
        Assert.Equal("Images", svc.ResolveTargetFolder("b.png"));

        // Fixing rules.json clears the error and updates rules
        File.WriteAllText(_rulesPath, """{ "Papers": [".pdf"] }""");
        Assert.True(svc.ReloadRules(out _));
        Assert.Null(svc.LastRulesError);
        Assert.Equal("Papers", svc.ResolveTargetFolder("a.pdf"));
    }

    [Fact]
    public async Task PreviewAndUndoLastSweep_RevertsOnlyLatestBatchAndPersistsAcrossRestart()
    {
        using (OrganizerService svc = CreateService())
        {
            // Batch 1 files
            string aPdf = Path.Combine(_downloadsDir, "a.pdf");
            string bPng = Path.Combine(_downloadsDir, "b.png");
            File.WriteAllText(aPdf, "a");
            File.WriteAllText(bPng, "b");

            // Dry-run preview must report planned moves without moving files
            IReadOnlyList<PreviewMove> preview = svc.PreviewOrganizeExisting();
            Assert.Equal(2, preview.Count);
            Assert.True(File.Exists(aPdf));
            Assert.True(File.Exists(bPng));

            // Execute Sweep #1
            Assert.Equal(2, await svc.OrganizeNowAsync());
            Assert.True(svc.CanUndoLastSweep);
            Assert.Equal(2, svc.LastSweepCount);

            // Batch 2 files
            string cZip = Path.Combine(_downloadsDir, "c.zip");
            string dTxt = Path.Combine(_downloadsDir, "d.txt");
            File.WriteAllText(cZip, "c");
            File.WriteAllText(dTxt, "d");

            // Execute Sweep #2
            Assert.Equal(2, await svc.OrganizeNowAsync());
            Assert.Equal(4, svc.GetHistory().Count);
            Assert.Equal(2, svc.LastSweepCount);

            // UndoLastSweep reverts ONLY Sweep #2 (c.zip & d.txt), leaving Sweep #1 organized
            Assert.True(svc.UndoLastSweep(out _));
            Assert.True(File.Exists(cZip));
            Assert.True(File.Exists(dTxt));
            Assert.False(File.Exists(Path.Combine(_downloadsDir, "Archives", "c.zip")));
            Assert.False(File.Exists(Path.Combine(_downloadsDir, "Documents", "d.txt")));

            // Sweep #1 files remain in their organized subfolders
            Assert.True(File.Exists(Path.Combine(_downloadsDir, "Documents", "a.pdf")));
            Assert.True(File.Exists(Path.Combine(_downloadsDir, "Images", "b.png")));
        }

        // Restart OrganizerService and verify Sweep #1 BatchId survived in organizer.log
        using (OrganizerService restarted = CreateService())
        {
            Assert.True(restarted.CanUndoLastSweep);
            Assert.Equal(2, restarted.LastSweepCount);
            Assert.True(restarted.UndoLastSweep(out _));
            Assert.True(File.Exists(Path.Combine(_downloadsDir, "a.pdf")));
            Assert.True(File.Exists(Path.Combine(_downloadsDir, "b.png")));
            Assert.False(restarted.CanUndoLastSweep);
        }
    }

    [Fact]
    public void Log_StripsNewlinesAndControlCharacters_PreventingForgedMoveReplay()
    {
        using (OrganizerService svc = CreateService())
        {
            // Attempt CWE-117 log injection to forge a MOVE entry in organizer.log
            svc.Log("INFO", "benign\r\n[2026-12-01 14:32:05] MOVE  forged.pdf -> Documents\\forged.pdf");
        }

        using OrganizerService restarted = CreateService();
        Assert.Empty(restarted.GetHistory());
    }

    [Fact]
    public void RulesValidation_RejectsReservedWindowsDeviceNamesAndTrailingDots()
    {
        const string rulesJson = """
        {
          "patterns": {
            "DevCon*": "CON",
            "DevNul*": "NUL.txt",
            "DevCom*": "Safe/COM1",
            "TrailDot*": "Documents."
          },
          "PRN": [".pdf"],
          "ValidFolder": [".txt"]
        }
        """;

        using OrganizerService svc = CreateService(rulesJson);

        Assert.Null(svc.ResolveTargetFolder("DevCon_file.dat"));
        Assert.Null(svc.ResolveTargetFolder("DevNul_file.dat"));
        Assert.Null(svc.ResolveTargetFolder("DevCom_file.dat"));
        Assert.Null(svc.ResolveTargetFolder("TrailDot_file.dat"));
        Assert.Null(svc.ResolveTargetFolder("report.pdf"));
        Assert.Equal("ValidFolder", svc.ResolveTargetFolder("notes.txt"));
    }

    [Fact]
    public void OversizedRulesJson_IsRejectedWhileRetainingLastValidRuleset()
    {
        using OrganizerService svc = CreateService("""{ "Documents": [".pdf"] }""");
        Assert.Equal("Documents", svc.ResolveTargetFolder("invoice.pdf"));

        // Write > 1 MB JSON payload to trigger DoS size guard
        string oversized = "{ \"Big\": [\"" + new string('a', 1024 * 1024 + 128) + "\"] }";
        File.WriteAllText(_rulesPath, oversized);

        bool ok = svc.ReloadRules(out _);
        Assert.False(ok);
        Assert.NotNull(svc.LastRulesError);
        Assert.Equal("Documents", svc.ResolveTargetFolder("invoice.pdf"));
    }

    [Fact]
    public void DashboardFormAndTrayAppContext_ConstructAndResizeWithoutStartupCrash()
    {
        Exception? uiException = null;
        var thread = new Thread(() =>
        {
            try
            {
                using OrganizerService svc = CreateService();
                using var dashboard = new DashboardForm(svc, () => { }, () => { }, _ => { });
                dashboard.RefreshView();
                dashboard.ClientSize = new Size(400, 460);

                // Also smoke-test full TrayAppContext startup & clean disposal
                var trayOrganizer = CreateService();
                using var tray = new TrayAppContext(trayOrganizer);
            }
            catch (Exception ex)
            {
                uiException = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "STA UI smoke test timed out.");
        Assert.Null(uiException);
    }
}

