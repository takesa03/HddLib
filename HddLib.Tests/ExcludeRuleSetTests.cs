using HddLib.Core.Scanning;
using HddLib.Core.Settings;

namespace HddLib.Tests;

public class ExcludeRuleSetTests
{
    [Fact]
    public void AnchoredRule_MatchesOnlyFromRoot()
    {
        var r = ExcludeRuleSet.Compile(new[] { @"\Windows\" });
        Assert.Equal(DirDecision.Skip, r.EvaluateDir("Windows", "Windows", false));
        Assert.Equal(DirDecision.Include, r.EvaluateDir(@"Backup\Windows", "Windows", false));
    }

    [Fact]
    public void NameRule_MatchesAnyLevel_CaseInsensitive()
    {
        var r = ExcludeRuleSet.Compile(new[] { "node_modules\\" });
        Assert.Equal(DirDecision.Skip, r.EvaluateDir(@"a\b\Node_Modules", "Node_Modules", false));
        // フォルダ専用なので同名のファイルには当たらない
        Assert.False(r.IsFileExcluded(@"a\node_modules", "node_modules", false));
    }

    [Fact]
    public void Wildcards_DoNotCrossSeparator()
    {
        var r = ExcludeRuleSet.Compile(new[] { @"\Program Files*\", @"\Users\*\AppData\" });
        Assert.Equal(DirDecision.Skip, r.EvaluateDir("Program Files (x86)", "Program Files (x86)", false));
        Assert.Equal(DirDecision.Skip, r.EvaluateDir(@"Users\taro\AppData", "AppData", false));
        Assert.Equal(DirDecision.Include, r.EvaluateDir(@"Users\taro\x\AppData", "AppData", false));
    }

    [Fact]
    public void FileRules()
    {
        var r = ExcludeRuleSet.Compile(new[] { "~$*", "*.tmp", "Thumbs.db" });
        Assert.True(r.IsFileExcluded(@"Docs\~$report.docx", "~$report.docx", false));
        Assert.True(r.IsFileExcluded(@"x.TMP", "x.TMP", false));
        Assert.True(r.IsFileExcluded(@"p\thumbs.db", "thumbs.db", false));
        Assert.False(r.IsFileExcluded(@"p\photo.jpg", "photo.jpg", false));
        Assert.True(r.IsFileExcluded(".hddlib_id", ".hddlib_id", false));   // 常に除外
    }

    [Fact]
    public void Negation_TraversesExcludedParentsToReachException()
    {
        var r = ExcludeRuleSet.Compile(new[] { @"\Users\*\AppData\", @"!\Users\*\AppData\Roaming\Stellarium\" });
        Assert.Equal(DirDecision.TraverseOnly, r.EvaluateDir(@"Users\taro\AppData", "AppData", false));
        Assert.Equal(DirDecision.TraverseOnly, r.EvaluateDir(@"Users\taro\AppData\Roaming", "Roaming", true));
        Assert.Equal(DirDecision.Skip, r.EvaluateDir(@"Users\taro\AppData\Local", "Local", true));
        Assert.Equal(DirDecision.Include, r.EvaluateDir(@"Users\taro\AppData\Roaming\Stellarium", "Stellarium", true));
        // 中だけ辿るフォルダの直下のファイルは記録しない
        Assert.True(r.IsFileExcluded(@"Users\taro\AppData\Roaming\x.txt", "x.txt", true));
    }

    [Fact]
    public void RegexRule()
    {
        var r = ExcludeRuleSet.Compile(new[] { @"re:^Temp\\\d+$" });
        Assert.Equal(DirDecision.Skip, r.EvaluateDir(@"Temp\123", "123", false));
        Assert.Equal(DirDecision.Include, r.EvaluateDir(@"Temp\abc", "abc", false));
    }

    [Fact]
    public void Validate_ReportsBadRegex()
    {
        Assert.Null(ExcludeRuleSet.Validate(@"\Windows\"));
        Assert.NotNull(ExcludeRuleSet.Validate("re:(unclosed"));
    }

    [Fact]
    public void DefaultPresets_Load_AndExcludeSystemFolders()
    {
        var s = SettingsStore.DefaultExclude();
        Assert.True(s.Presets.Count >= 7);
        var r = ExcludeRuleSet.FromSettings(s);
        Assert.Equal(DirDecision.Skip, r.EvaluateDir("$Recycle.Bin", "$Recycle.Bin", false));
        Assert.Equal(DirDecision.Skip, r.EvaluateDir(@"Users\taro\AppData", "AppData", false));
        Assert.Equal(DirDecision.Include, r.EvaluateDir(@"Users\taro\Pictures", "Pictures", false));

        // ボリュームごとにプリセットを無効にできる
        var r2 = ExcludeRuleSet.FromSettings(s, disabledPresets: new[] { "開発用の生成物" });
        Assert.Equal(DirDecision.Include, r2.EvaluateDir(@"src\bin", "bin", false));
    }

    [Fact]
    public void DefaultExtensions_ContainUserList()
    {
        var f = ExtensionFilter.FromSettings(SettingsStore.DefaultExtensions());
        foreach (var e in new[] { "jpg", "fits", "ser", "tif", "mp4", "stl", "mpg", "avi", "txt", "md", "pdf", "cr2", "aup", "pspimage", "m4a", "vsp", "vhd", "vhdx" })
            Assert.True(f.IsTarget(e), e);
        Assert.False(f.IsTarget("dll"));
        Assert.Equal("fits", ExtensionFilter.ExtensionOf("M42_001.FITS"));
        Assert.Equal("", ExtensionFilter.ExtensionOf(".gitignore"));
    }
}
