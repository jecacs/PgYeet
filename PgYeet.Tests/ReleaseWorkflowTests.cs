using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace PgYeet.Tests;

public sealed class ReleaseWorkflowTests : IDisposable
{
    private const string PackageName = "PgYeet.1.0.0.nupkg";
    private const string SymbolName = "PgYeet.1.0.0.snupkg";
    private const string StageStepName = "Stage or recover exact release assets";
    private const string PublishStepName = "Verify and publish GitHub Release";
    private readonly string _directory = Directory.CreateTempSubdirectory("pgyeet-release-test-").FullName;
    private readonly Dictionary<string, string> _environment;

    public ReleaseWorkflowTests()
    {
        File.WriteAllText(Path.Combine(_directory, "state.json"), "{\"releases\":[]}");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh.sh"), Path.Combine(_directory, "gh"));

        File.WriteAllText(Path.Combine(_directory, "curl"),
            "#!/bin/sh\nprintf '%s' \"${FAKE_HTTP_STATUS:-404}\"\n");

        if (!OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { "gh", "curl" })
                File.SetUnixFileMode(Path.Combine(_directory, name),
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _environment = new Dictionary<string, string>
        {
            ["PATH"] = _directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
            ["FAKE_RELEASE_ROOT"] = _directory,
            ["PACKAGE_NAME"] = PackageName,
            ["SYMBOL_NAME"] = SymbolName,
            ["VERSION"] = "1.0.0",
            ["GITHUB_REPOSITORY"] = "jecacs/PgYeet",
            ["GITHUB_REF"] = "refs/tags/v1.0.0",
            ["GITHUB_REF_NAME"] = "v1.0.0",
            ["GITHUB_SHA"] = new string('a', 40),
            ["GITHUB_OUTPUT"] = Path.Combine(_directory, "output"),
            ["RUNNER_TEMP"] = _directory,
            ["GH_TOKEN"] = "fake",
        };

        WriteCandidate("original");
    }

    [Fact]
    public async Task First_run_preserves_attested_candidate()
    {
        await RunStep();
        Assert.Equal(ReadAsset("candidate", PackageName), ReadAsset("canonical", PackageName));
        Assert.True(ReadState()["releases"]![0]!["draft"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Retry_recovers_original_bytes_instead_of_repacked_candidate()
    {
        await RunStep();
        var original = ReadAsset("canonical", PackageName);
        WriteCandidate("repacked");
        await RunStep();
        Assert.Equal(original, ReadAsset("canonical", PackageName));
    }

    [Fact]
    public async Task Invalid_symbols_attestation_blocks_staging()
    {
        var path = Path.Combine(_directory, "candidate", SymbolName);
        File.WriteAllText(path, "tampered");
        File.WriteAllText(path + ".sha256", $"{Hash(File.ReadAllBytes(path))}  {SymbolName}\n");
        await RunStep(success: false);
        Assert.Empty(ReadState()["releases"]!.AsArray());
    }

    [Fact]
    public async Task Incomplete_draft_is_not_overwritten()
    {
        await RunStep();
        Mutate(state => state["releases"]![0]!["assets"]!.AsArray().RemoveAt(0));
        var original = ReadState().ToJsonString();
        await RunStep(success: false);
        Assert.Equal(original, ReadState().ToJsonString());
    }

    [Fact]
    public async Task Wrong_source_commit_is_rejected()
    {
        await RunStep();
        Mutate(state => state["releases"]![0]!["target_commitish"] = new string('b', 40));
        await RunStep(success: false);
    }

    [Fact]
    public async Task Tampered_canonical_package_is_not_replaced_on_retry()
    {
        await RunStep();
        var asset = Path.Combine(_directory, "201");
        File.WriteAllText(asset, "tampered canonical package");
        await RunStep(success: false);
        Assert.Equal("tampered canonical package", File.ReadAllText(asset));
    }

    [Fact]
    public async Task Ambiguous_releases_are_rejected()
    {
        await RunStep();
        Mutate(state => state["releases"]!.AsArray().Add(state["releases"]![0]!.DeepClone()));
        await RunStep(success: false);
    }

    [Theory]
    [InlineData("200")]
    [InlineData("503")]
    public async Task Only_unused_nuget_version_authorizes_new_staging(string status)
    {
        _environment["FAKE_HTTP_STATUS"] = status;
        await RunStep(success: false);
        Assert.Empty(ReadState()["releases"]!.AsArray());
    }

    [Fact]
    public async Task Publish_and_retry_use_the_verified_release_id()
    {
        await RunStep();
        Directory.Move(Path.Combine(_directory, "canonical"), Path.Combine(_directory, "artifacts"));
        _environment["RELEASE_ID"] = "101";
        _environment["PACKAGE_SHA256"] = Hash(ReadAsset("artifacts", PackageName));
        _environment["SYMBOL_SHA256"] = Hash(ReadAsset("artifacts", SymbolName));
        await RunStep(PublishStepName);
        await RunStep(PublishStepName);
        Assert.False(ReadState()["releases"]![0]!["draft"]!.GetValue<bool>());
        await RunStep();
    }

    [Theory]
    [InlineData("\n", 2, 2)]
    [InlineData("\n", 6, 4)]
    [InlineData("\r\n", 2, 2)]
    [InlineData("\r\n", 6, 4)]
    public void Script_extraction_preserves_bodies_with_different_line_endings_and_indentation(
        string lineEnding,
        int stepIndentation,
        int scriptIndentation)
    {
        var step = new string(' ', stepIndentation);
        var property = step + "  ";
        var body = property + new string(' ', scriptIndentation);

        var workflow = string.Join(lineEnding, new[]
        {
            "steps:",
            $"{step}- name: {StageStepName}",
            $"{property}shell: bash",
            $"{property}run: |",
            $"{body}echo stage",
            $"{body}  echo nested",
            "",
            $"{step}- name: {PublishStepName}",
            $"{property}run: |",
            $"{body}echo publish",
            $"{step}- name: Following step",
            $"{property}run: echo after",
        });

        Assert.Equal("echo stage\n  echo nested\n", ExtractScript(workflow, StageStepName));
        Assert.Equal("echo publish", ExtractScript(workflow, PublishStepName));
    }

    [Theory]
    [InlineData("", "Expected exactly one 'run' property")]
    [InlineData("  run: echo inline", "Expected a literal 'run: |' block")]
    [InlineData("  run: |\n", "Expected a nonempty script")]
    [InlineData("  run: |\n    echo one\n   echo two", "Inconsistent script indentation")]
    public void Script_extraction_reports_unexpected_structure(string body, string message)
    {
        var error = Record.Exception(() => ExtractScript($"- name: {StageStepName}\n{body}", StageStepName));

        Assert.NotNull(error);
        Assert.Contains(message, error.Message);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private void WriteCandidate(string content)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_directory, "candidate")).FullName;
        var hashes = new JsonObject();

        foreach (var name in new[] { PackageName, SymbolName })
        {
            var data = Encoding.UTF8.GetBytes(content + name);
            File.WriteAllBytes(Path.Combine(directory, name), data);
            hashes[name] = Hash(data);
            File.WriteAllText(Path.Combine(directory, name + ".sha256"), $"{Hash(data)}  {name}\n");
        }

        File.WriteAllText(Path.Combine(directory, PackageName + ".sigstore.json"), hashes.ToJsonString());
    }

    private async Task RunStep(string name = StageStepName, bool success = true)
    {
        var workflow = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "release.yml"));
        var script = ExtractScript(workflow, name);

        var start = new ProcessStartInfo("bash")
        {
            WorkingDirectory = _directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var argument in new[] { "-euo", "pipefail", "-c", script })
            start.ArgumentList.Add(argument);

        foreach (var (key, value) in _environment)
            start.Environment[key] = value;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(success == (process.ExitCode == 0), await output + await error);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static string ExtractScript(string workflow, string name)
    {
        // The two known steps use plain names and a final literal run block, not arbitrary YAML.
        var lines = workflow.ReplaceLineEndings("\n").Split('\n');

        var steps = Enumerable.Range(0, lines.Length)
            .Where(index => lines[index].Trim() == $"- name: {name}")
            .ToArray();

        Assert.True(steps.Length == 1, $"Expected exactly one workflow step named '{name}', found {steps.Length}.");
        var stepStart = steps[0];
        var stepIndentation = Indentation(lines[stepStart]);
        var stepEnd = stepStart + 1;

        while (stepEnd < lines.Length &&
               (string.IsNullOrWhiteSpace(lines[stepEnd]) || Indentation(lines[stepEnd]) > stepIndentation))
            stepEnd++;

        var propertyIndentation = stepIndentation + 2;

        var runs = Enumerable.Range(stepStart + 1, stepEnd - stepStart - 1)
            .Where(index => Indentation(lines[index]) == propertyIndentation &&
                            lines[index].TrimStart().StartsWith("run:", StringComparison.Ordinal))
            .ToArray();

        Assert.True(runs.Length == 1, $"Expected exactly one 'run' property in workflow step '{name}', found {runs.Length}.");
        Assert.True(lines[runs[0]].Trim() == "run: |", $"Expected a literal 'run: |' block in workflow step '{name}'.");

        var body = lines[(runs[0] + 1)..stepEnd];

        var firstLine = body.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))
                        ?? throw new InvalidOperationException($"Expected a nonempty script in workflow step '{name}'.");

        var bodyIndentation = Indentation(firstLine);

        Assert.True(bodyIndentation > propertyIndentation &&
                    body.All(line => string.IsNullOrWhiteSpace(line) || Indentation(line) >= bodyIndentation),
            $"Inconsistent script indentation in workflow step '{name}'; expected a final literal run block.");

        return string.Join('\n', body.Select(line => string.IsNullOrWhiteSpace(line) ? "" : line[bodyIndentation..]));
    }

    private static int Indentation(string line) => line.Length - line.TrimStart(' ').Length;

    private byte[] ReadAsset(string directory, string name)
        => File.ReadAllBytes(Path.Combine(_directory, directory, name));

    private JsonNode ReadState() => JsonNode.Parse(File.ReadAllText(Path.Combine(_directory, "state.json")))!;

    private void Mutate(Action<JsonNode> change)
    {
        var state = ReadState();
        change(state);
        File.WriteAllText(Path.Combine(_directory, "state.json"), state.ToJsonString());
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}
