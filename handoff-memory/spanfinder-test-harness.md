---
name: spanfinder-test-harness
description: "Commands and environment variables for SPAN Finder build, tests, and local remote-protocol validation"
metadata:
  node_type: memory
  type: reference
  originSessionId: c045727d-3828-4034-9c3d-42dc215e435e
  modified: 2026-11-28T03:28:03.631Z
---

Build: `dotnet build src\Span\Span\Span.csproj -c Debug -p:Platform=x64`. Tests: `dotnet test src\Span\Span.Tests\Span.Tests.csproj -c Debug -p:Platform=x64`. The repo pins .NET SDK 8.0.406 via `global.json`; no `dotnet run` for WinUI.

Unpackaged smoke run: `src\Span\Span\bin\x64\Debug\net8.0-windows10.0.19041.0\Span.exe`. Settings fall back to `%LOCALAPPDATA%\Span\settings.json` when MSIX identity is absent; queue state is `%LOCALAPPDATA%\Span\transfer-queue.json`.

Remote provider integration tests: `src/Span/Span.Tests/Integration/RemoteProviderIntegrationTests.cs`; environment variables and matrix are documented in `src/Span/Span.Tests/Integration/README.md` and `tools/remote-test-servers/README.md`. Local FTP/FTPS harness is `tools/remote-test-servers/mini_ftp.py` (stdlib only). Local SFTP was validated with a temporary OpenSSH sshd on 127.0.0.1:2222, key auth, base path `/C:/...`.
