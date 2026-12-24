using System.Diagnostics;

namespace ElectroFlow.SimEngine.Arduino;

public static class ArduinoCompilerService
{
    private static string? _cachedArduinoCliPath;
    private static bool _probedCli;

    public static string? FindArduinoCli()
    {
        if (_probedCli) return _cachedArduinoCliPath;
        _probedCli = true;

        var candidates = new List<string> { "arduino-cli", "arduino-cli.exe" };
        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.Add(Path.Combine(localApp, "Programs", "Arduino CLI", "arduino-cli.exe"));
        candidates.Add(Path.Combine(progFiles, "Arduino CLI", "arduino-cli.exe"));
        candidates.Add(Path.Combine(progFiles, "arduino-cli", "arduino-cli.exe"));

        foreach (string cand in candidates)
        {
            try
            {
                if (Path.IsPathRooted(cand) && !File.Exists(cand)) continue;
                var psi = new ProcessStartInfo(cand, "version")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null && proc.WaitForExit(2000) && proc.ExitCode == 0)
                {
                    _cachedArduinoCliPath = cand;
                    return cand;
                }
            }
            catch
            {
                // Ignore missing candidates
            }
        }
        return null;
    }

    public static async Task<CompileResult> CompileSketchAsync(string sketchCode, CancellationToken ct = default)
    {
        string? cli = FindArduinoCli();
        if (!string.IsNullOrEmpty(cli))
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "ElectroFlow_Sketch_" + Guid.NewGuid().ToString("N")[..8]);
            string sketchDir = Path.Combine(tempRoot, "Sketch");
            string outDir = Path.Combine(tempRoot, "Build");
            Directory.CreateDirectory(sketchDir);
            Directory.CreateDirectory(outDir);

            try
            {
                string inoPath = Path.Combine(sketchDir, "Sketch.ino");
                await File.WriteAllTextAsync(inoPath, sketchCode, ct);

                var psi = new ProcessStartInfo(cli, $"compile --fqbn arduino:avr:uno --output-dir \"{outDir}\" \"{sketchDir}\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    string stdout = await proc.StandardOutput.ReadToEndAsync(ct);
                    string stderr = await proc.StandardError.ReadToEndAsync(ct);
                    await proc.WaitForExitAsync(ct);

                    string? hexFile = Directory.GetFiles(outDir, "*.ino.hex").FirstOrDefault()
                                   ?? Directory.GetFiles(outDir, "*.hex").FirstOrDefault();
                    string? elfFile = Directory.GetFiles(outDir, "*.ino.elf").FirstOrDefault()
                                   ?? Directory.GetFiles(outDir, "*.elf").FirstOrDefault();

                    if (proc.ExitCode == 0 && (!string.IsNullOrEmpty(hexFile) || !string.IsNullOrEmpty(elfFile)))
                    {
                        string? hexText = hexFile is not null ? await File.ReadAllTextAsync(hexFile, ct) : null;
                        string? persistedElf = null;
                        if (elfFile is not null)
                        {
                            persistedElf = Path.Combine(Path.GetTempPath(), $"ElectroFlow_fw_{Guid.NewGuid().ToString("N")[..6]}.elf");
                            File.Copy(elfFile, persistedElf, overwrite: true);
                        }
                        return new CompileResult(
                            true,
                            hexText,
                            persistedElf,
                            $"arduino-cli compile succeeded:\n{stdout}".Trim(),
                            UsedArduinoCli: true);
                    }

                    // If arduino-cli lacks AVR core offline, fall back gracefully to built-in compiler
                    var fallback = BuiltinInoCompiler.Compile(sketchCode);
                    if (fallback.Success)
                    {
                        return fallback with
                        {
                            LogOutput = $"arduino-cli exited {proc.ExitCode} ({stderr.Trim()}); compiled via built-in ElectroFlow AVR compiler."
                        };
                    }
                    return new CompileResult(false, null, null, $"arduino-cli failed:\n{stderr}\n{stdout}".Trim(), UsedArduinoCli: true);
                }
            }
            catch
            {
                // Fall through to built-in compiler
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        return await Task.Run(() => BuiltinInoCompiler.Compile(sketchCode), ct);
    }
}
