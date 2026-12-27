using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AgyClip.Models;
using AgyClip.Native;
using Xunit;

namespace AgyClip.Tests;

/// <summary>
/// Machine-enforced architectural guardrails preventing entropy regressions across parallel Agent development.
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string SrcRoot = Path.Combine(RepoRoot, "src", "AgyClip");

    [Fact]
    public void DomainModels_HaveZeroDependenciesOnPresentationStorageOrNative()
    {
        var forbiddenUsings = new[]
        {
            "AgyClip.Views",
            "AgyClip.ViewModels",
            "AgyClip.Storage",
            "AgyClip.Native",
            "AgyClip.Infrastructure",
            "Microsoft.Data.Sqlite",
            "System.Windows"
        };

        var files = Directory.GetFiles(Path.Combine(SrcRoot, "Models"), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var content = File.ReadAllText(file);
            foreach (var forbidden in forbiddenUsings)
            {
                Assert.DoesNotContain($"using {forbidden}", content, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ServicesLayer_HasZeroDependenciesOnPresentation()
    {
        var files = Directory.GetFiles(Path.Combine(SrcRoot, "Services"), "*.cs", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain("using AgyClip.Views", content, StringComparison.Ordinal);
            Assert.DoesNotContain("using AgyClip.ViewModels", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PresentationLayer_NeverTouchesConcreteSqliteRepository()
    {
        var viewFiles = Directory.GetFiles(Path.Combine(SrcRoot, "Views"), "*.cs", SearchOption.AllDirectories);
        var vmFiles = Directory.GetFiles(Path.Combine(SrcRoot, "ViewModels"), "*.cs", SearchOption.AllDirectories);

        foreach (var file in viewFiles.Concat(vmFiles))
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain("SqliteClipRepository", content, StringComparison.Ordinal);
            Assert.DoesNotContain("Microsoft.Data.Sqlite", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SettingsPersistence_HasSingleCanonicalCaller_AppSettingsStore()
    {
        var allSourceFiles = Directory.GetFiles(SrcRoot, "*.cs", SearchOption.AllDirectories);
        var callers = new List<string>();

        foreach (var file in allSourceFiles)
        {
            var name = Path.GetFileName(file);
            if (name is "Contracts.cs" or "SqliteClipRepository.cs")
                continue;

            var content = File.ReadAllText(file);
            if (content.IndexOf(".SaveSettings(", StringComparison.Ordinal) >= 0)
                callers.Add(name);
        }

        Assert.Single(callers);
        Assert.Equal("AppSettingsStore.cs", callers[0]);
    }

    [Fact]
    public void PresentationLayer_NeverCallsWindowDragMove()
    {
        var viewFiles = Directory.GetFiles(Path.Combine(SrcRoot, "Views"), "*.cs", SearchOption.AllDirectories);
        foreach (var file in viewFiles)
        {
            var executableLines = File.ReadAllLines(file)
                .Where(line => !line.TrimStart().StartsWith("//", StringComparison.Ordinal));
            var codeOnly = string.Join(Environment.NewLine, executableLines);
            Assert.DoesNotMatch(@"\bDragMove\s*\(", codeOnly);
        }
    }

    [Fact]
    public void StandardClipboardFormatIds_AreDefinedOnlyInClipboardFormatIds()
    {
        var allSourceFiles = Directory.GetFiles(SrcRoot, "*.cs", SearchOption.AllDirectories);
        foreach (var file in allSourceFiles)
        {
            if (Path.GetFileName(file) == "ClipboardFormatIds.cs")
                continue;

            var content = File.ReadAllText(file);
            Assert.DoesNotMatch(@"const\s+uint\s+CF_", content);
        }
    }

    [Fact]
    public void AppSettings_DefaultInstance_ContainsNoNaNOrInfinityValues()
    {
        var settings = new AppSettings();
        foreach (var prop in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var val = prop.GetValue(settings);
            if (val is double d)
            {
                Assert.False(double.IsNaN(d), $"AppSettings.{prop.Name} must not default to NaN.");
                Assert.False(double.IsInfinity(d), $"AppSettings.{prop.Name} must not default to Infinity.");
            }
        }
    }

    [Fact]
    public void Win32FileOrFolderDialog_ComInteropSignaturesAreSafe()
    {
        const BindingFlags NestedFlags = BindingFlags.NonPublic | BindingFlags.Public;
        var hostType = typeof(Win32FileOrFolderDialog);

        var fileOpenDialogType = hostType.GetNestedType("IFileOpenDialog", NestedFlags);
        var eventsType = hostType.GetNestedType("IFileDialogEvents", NestedFlags);
        var oleWindowType = hostType.GetNestedType("IOleWindow", NestedFlags);
        var shellItemType = hostType.GetNestedType("IShellItem", NestedFlags);
        var sinkType = hostType.GetNestedType("DialogEventSink", NestedFlags);

        Assert.NotNull(fileOpenDialogType);
        Assert.NotNull(eventsType);
        Assert.NotNull(oleWindowType);
        Assert.NotNull(shellItemType);
        Assert.NotNull(sinkType);

        var adviseMethod = fileOpenDialogType!.GetMethod("Advise");
        Assert.NotNull(adviseMethod);
        Assert.Equal(eventsType, adviseMethod!.GetParameters()[0].ParameterType);

        var classInterfaceAttr = sinkType!.GetCustomAttribute<ClassInterfaceAttribute>();
        Assert.NotNull(classInterfaceAttr);
        Assert.Equal(ClassInterfaceType.None, classInterfaceAttr!.Value);

        var rawPtrParamNames = new HashSet<string>(StringComparer.Ordinal) { "pfd", "psiFolder", "psi" };
        foreach (var method in eventsType!.GetMethods())
        {
            foreach (var param in method.GetParameters())
            {
                if (param.Name is not null && rawPtrParamNames.Contains(param.Name))
                {
                    Assert.True(
                        param.ParameterType == typeof(IntPtr),
                        $"IFileDialogEvents.{method.Name}({param.Name}) must be IntPtr to avoid wrong-IID COM marshalling.");
                }
            }
        }

        var getDisplayName = shellItemType!.GetMethod("GetDisplayName");
        Assert.NotNull(getDisplayName);
        Assert.Equal(typeof(IntPtr).MakeByRefType(), getDisplayName!.GetParameters()[1].ParameterType);

        var getFileName = fileOpenDialogType.GetMethod("GetFileName");
        Assert.NotNull(getFileName);
        Assert.Equal(typeof(IntPtr).MakeByRefType(), getFileName!.GetParameters()[0].ParameterType);

        var getWindow = oleWindowType!.GetMethod("GetWindow");
        Assert.NotNull(getWindow);
        Assert.Equal(typeof(IntPtr).MakeByRefType(), getWindow!.GetParameters()[0].ParameterType);
    }

    [Fact]
    public void MainWindow_RemainsThinShellWithinComplexityBudget()
    {
        var xamlLines = File.ReadAllLines(Path.Combine(SrcRoot, "Views", "MainWindow.xaml")).Length;
        var csLines = File.ReadAllLines(Path.Combine(SrcRoot, "Views", "MainWindow.xaml.cs")).Length;

        Assert.True(xamlLines <= 120, $"MainWindow.xaml grew to {xamlLines} lines (budget <= 120). Extract cohesive UserControls.");
        Assert.True(csLines <= 450, $"MainWindow.xaml.cs grew to {csLines} lines (budget <= 450). Extract deep Controllers.");
    }

    private static string FindRepoRoot()
    {
        var start = Path.GetDirectoryName(typeof(ArchitectureTests).Assembly.Location) ?? AppContext.BaseDirectory;
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgyClip.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate AgyClip.sln from test base directory.");
    }
}
