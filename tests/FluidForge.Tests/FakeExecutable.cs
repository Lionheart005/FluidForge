using System;
using System.IO;

namespace FluidForge.Tests
{
    /// <summary>
    /// Creates tiny platform-specific executables for tests that need a deterministic external tool
    /// (e.g. "Gmsh fails with exit code 1") independent of which real solvers are installed on the machine.
    /// </summary>
    internal static class FakeExecutable
    {
        /// <summary>
        /// Writes an executable into <paramref name="directory"/> that prints <paramref name="message"/>
        /// and exits with <paramref name="exitCode"/>. Returns its absolute path.
        /// </summary>
        public static string CreateExiting(string directory, string name, int exitCode, string message = "Error   : fake tool failure")
        {
            Directory.CreateDirectory(directory);
            if (OperatingSystem.IsWindows())
            {
                string cmdPath = Path.Combine(directory, name + ".cmd");
                File.WriteAllText(cmdPath, $"@echo off\r\necho {message}\r\nexit /b {exitCode}\r\n");
                return cmdPath;
            }

            string shPath = Path.Combine(directory, name);
            File.WriteAllText(shPath, $"#!/bin/sh\necho \"{message}\"\nexit {exitCode}\n");
            File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return shPath;
        }

        /// <summary>Creates an empty placeholder file (used as a fake fallback candidate for the resolver).</summary>
        public static string CreatePlaceholder(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Empty);
            return path;
        }
    }
}
