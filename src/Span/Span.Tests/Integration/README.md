# Remote provider integration tests

`RemoteProviderIntegrationTests` exercises the real FTP / FTPS / SFTP provider
implementations against an actual server. The tests are skipped when the
corresponding environment variables are not present, so normal test runs stay
fast and deterministic.

The same file also verifies upload resume, range download, atomic replace,
mtime preservation (best effort), delete, and host-key/certificate trust
bootstrap.

## Variables

For SFTP:

```
SPAN_TEST_SFTP_HOST
SPAN_TEST_SFTP_PORT
SPAN_TEST_SFTP_USER
SPAN_TEST_SFTP_PASSWORD
SPAN_TEST_SFTP_KEY          # optional; passphrase/key file authentication
SPAN_TEST_SFTP_BASE_PATH    # optional writable base path, default "/"
```

For FTP:

```
SPAN_TEST_FTP_HOST
SPAN_TEST_FTP_PORT
SPAN_TEST_FTP_USER
SPAN_TEST_FTP_PASSWORD
SPAN_TEST_FTP_BASE_PATH     # optional writable base path, default "/"
```

For FTPS:

```
SPAN_TEST_FTPS_HOST
SPAN_TEST_FTPS_PORT
SPAN_TEST_FTPS_USER
SPAN_TEST_FTPS_PASSWORD
SPAN_TEST_FTPS_BASE_PATH
SPAN_TEST_FTPS_IMPLICIT=1   # optional; default Explicit
```

Run with:

```powershell
dotnet test src\Span\Span.Tests\Span.Tests.csproj -p:Platform=x64 `
  --filter FullyQualifiedName~RemoteProviderIntegrationTests
```

## Test server matrix

Run this at least once against:

| Protocol | Implementation | Notes |
|---|---|---|
| SFTP | OpenSSH | password + ed25519/RSA key, host-key change |
| SFTP | another server (e.g. Synology, Bitvise) | Unicode names, mtime, permissions |
| FTP | local FTP server | passive mode, REST/APPE resume |
| FTPS | Explicit (AUTH TLS on 21) | self-signed -> trust prompt |
| FTPS | Implicit (TLS on 990) | `SPAN_TEST_FTPS_IMPLICIT=1` |

A practical local setup:

- SFTP: an OpenSSH server reachable at `127.0.0.1:2222`, with a dedicated
  writable directory. On Windows OpenSSH, SFTP paths look like
  `/C:/Users/...`, so set `SPAN_TEST_SFTP_BASE_PATH` accordingly.
- FTP/FTPS: pyftpdlib (Explicit TLS) or any test FTP server. Use a disposable
  account and a disposable directory.
- Docker alternatives: `atmoz/sftp` for SFTP, `stilliard/pure-ftpd` for FTP/FTPS.

The tests create only `/span-it-<guid>` under the configured base path and
delete it in a `finally` block. Do not point them at a production directory.
