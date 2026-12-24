using ElectroFlow.App.ViewModels;
using Xunit;

namespace ElectroFlow.Tests;

public sealed class Phase8UiRedesignTests
{
    private static string CreateTempDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"EmbedSenseUiTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void WorkspaceLayout_PersistsPanelGeometryTabsAndMotionAcrossReloads()
    {
        string dir = CreateTempDir();
        try
        {
            var layout = new WorkspaceLayoutViewModel(dir);
            layout.LeftSidebarWidth = 285;
            layout.RightSidebarWidth = 408;
            layout.BottomConsoleHeight = 250;
            layout.IsLeftSidebarExpanded = false;
            layout.IsRightSidebarExpanded = true;
            layout.IsBottomConsoleExpanded = true;
            layout.ActiveRightTabIndex = 2; // EmbedSense AI Copilot
            layout.ActiveConsoleTabIndex = 3; // Simulation Diagnostics
            layout.ReduceMotion = true;
            layout.RecordRecentFile(@"C:\temp\demo_alpha.eflow");
            layout.RecordRecentFile(@"C:\temp\demo_beta.eflow");
            layout.RecordRecentFile(@"C:\temp\demo_alpha.eflow"); // Moves to index 0 without duplicate

            Assert.True(File.Exists(layout.LayoutFilePath));

            var reloaded = new WorkspaceLayoutViewModel(dir);
            Assert.Equal(285, reloaded.LeftSidebarWidth);
            Assert.Equal(408, reloaded.RightSidebarWidth);
            Assert.Equal(250, reloaded.BottomConsoleHeight);
            Assert.False(reloaded.IsLeftSidebarExpanded);
            Assert.True(reloaded.IsRightSidebarExpanded);
            Assert.True(reloaded.IsBottomConsoleExpanded);
            Assert.Equal(2, reloaded.ActiveRightTabIndex);
            Assert.True(reloaded.IsAiTabActive);
            Assert.Equal(3, reloaded.ActiveConsoleTabIndex);
            Assert.True(reloaded.IsDiagnosticsConsoleActive);
            Assert.True(reloaded.ReduceMotion);
            Assert.Equal(2, reloaded.RecentFiles.Count);
            Assert.EndsWith("demo_alpha.eflow", reloaded.RecentFiles[0], StringComparison.OrdinalIgnoreCase);

            // Auto-expand console when selecting a collapsed console tab property
            reloaded.IsBottomConsoleExpanded = false;
            reloaded.IsSerialConsoleActive = true;
            Assert.True(reloaded.IsBottomConsoleExpanded);
            Assert.Equal(1, reloaded.ActiveConsoleTabIndex);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void MainWindowViewModel_PopulatesSpecTilesCommandPaletteAndFirmwareMetrics()
    {
        using var vm = new MainWindowViewModel();

        // Spec-tile metadata populated
        var allItems = vm.PaletteGroups.SelectMany(g => g.Items).ToList();
        Assert.NotEmpty(allItems);
        var unoItem = allItems.First(i => i.TypeId == "arduino_uno");
        Assert.Contains("ATmega328P", unoItem.SpecLine);
        Assert.Equal("28P", unoItem.PinCountBadge);
        Assert.Equal("MCU", unoItem.FilterBucket);

        // Command palette filtering + AI query suggestion fallback
        vm.OpenCommandPaletteCommand.Execute(null);
        Assert.True(vm.IsCommandPaletteOpen);
        vm.CommandPaletteQuery = "Resistor";
        Assert.Contains(vm.FilteredCommandPaletteItems, c => c.Title.Contains("Resistor", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(vm.FilteredCommandPaletteItems, c => c.ActionKind == "AskAi" && c.Payload == "Resistor");
        vm.CloseCommandPaletteCommand.Execute(null);
        Assert.False(vm.IsCommandPaletteOpen);

        // Firmware line numbers & Ctrl+F find matching
        vm.SketchCode = "void setup() {\n  pinMode(13, OUTPUT);\n}\nvoid loop() {\n  digitalWrite(13, HIGH);\n}";
        Assert.Equal("6 lines", vm.FirmwareLineCountText);
        Assert.Equal("1\n2\n3\n4\n5\n6", vm.FirmwareLineNumbersText);
        vm.FirmwareFindQuery = "13";
        Assert.Contains("2 match(es)", vm.FirmwareFindMatchText);
    }
}
