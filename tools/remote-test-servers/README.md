# Local FTP/FTPS test server

`mini_ftp.py` is a dependency-free, localhost-only FTP/FTPS server for the
SPAN Finder provider integration tests. It is not production software.

It supports passive mode, Unix `LIST`, `SIZE`/`MDTM`/`MFMT`, `REST`/`APPE`,
rename/delete/mkdir, explicit `AUTH TLS`, and an optional implicit TLS port.

## Start

Generate a disposable self-signed certificate (Git for Windows includes
`openssl`):

```bash
openssl req -x509 -newkey rsa:2048 -nodes \
  -keyout key.pem -out cert.pem -days 2 -subj "/CN=127.0.0.1"
```

Run:

```bash
python mini_ftp.py --root C:/Temp/span-ftp-root \
  --port 2121 --tls-port 2122 --implicit-port 2123 \
  --cert C:/Temp/cert.pem --key C:/Temp/key.pem
```

Then set the `SPAN_TEST_FTP_*`, `SPAN_TEST_FTPS_*` environment variables
described in `src/Span/Span.Tests/Integration/README.md` and run:

```powershell
dotnet test src\Span\Span.Tests\Span.Tests.csproj -p:Platform=x64 `
  --filter FullyQualifiedName~RemoteProviderIntegrationTests
```

Explicit FTPS uses port 2122. For implicit FTPS set `SPAN_TEST_FTPS_IMPLICIT=1`
and use 2123.

For real-server validation use disposable accounts/directories, not
production data.
