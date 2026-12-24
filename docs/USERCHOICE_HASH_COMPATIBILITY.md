# UserChoice Hash Compatibility

EverDefault writes `UserChoice\Hash` values with the "patent hash" algorithm implemented in
`src/EverDefault.Registry/UserChoice/UserChoiceHashAlgorithm.cs`. The implementation is
validated against Windows-generated registry values, not only against self-consistency tests.

## Verified compatible builds

| Windows family | Captured build | Verification source | Result |
| --- | --- | --- | --- |
| Windows 10 22H2 | 10.0.19045.6456 | Fresh Windows 10 Hyper-V VM defaults | All captures match |
| Windows 10 22H2 | 10.0.19045.7291 | Windows 10 host defaults | All captures match |
| Windows 11 26H2 | 10.0.26300.10251 | Fresh Windows 11 Hyper-V VM defaults | All captures match |

The checked-in golden vectors live in
`tests/EverDefault.Tests/TestData/UserChoiceGoldenVectors.json`. Each vector records the Windows
version/build, file extension or URL protocol, user SID, ProgId, raw `LastWriteTimeUtc` read with
`RegQueryInfoKey`, local timestamp, timezone, source registry path, and the `Hash` value generated
by Windows. The tests compare `UserChoiceHashAlgorithm.Compute` against those captured values and
fail on any mismatch for a supported vector.

Coverage includes representative file extensions (`.pdf`, `.txt`, `.html`, `.jpg`, `.png`, `.mp4`,
etc.), URL protocols (`http`, `https`, `mailto`, `microsoft-edge`, etc.), multiple ProgIds, and
timestamps at whole-minute and near-minute boundaries. All current captures were taken in China
Standard Time (UTC+08:00). The hash input truncates the key's last-write time to a local minute;
future captures from other timezones should be added before claiming broader timezone coverage.

## Known unsupported / version-dependent behavior

- **Windows 8.1 (build 9600)**: UserChoice entries exist, but the hash is produced by a different
  algorithm. All 60 captured Win8.1 vectors failed to match the Win10/Win11 implementation, so the
  current hash implementation intentionally reports `RequiresUserChoiceHash == false` for Win8.
  Representative Win8.1 captures are retained under `knownUnsupportedVectors` in the vector file
  for documentation, and a test guards that they are not exposed as supported.
- **Windows 7**: not covered by UserChoice-hash captures; the traditional association path is used.
- Windows updates may change the hash algorithm without changing the visible file-extension UI.
  If a new build stops matching, capture fresh vectors and add them before expanding the verified
  build list. Do not update `expectedHash` values to make a failing implementation pass.

## Reproducing captures

1. On a real Windows machine with the desired default associations, run
   `tools/Capture-UserChoiceVectors.ps1` (PowerShell 4+ compatible):

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File tools\Capture-UserChoiceVectors.ps1 `
       -OutputPath .\captured.json
   ```

2. The script scans `HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\*\UserChoice`
   and `HKCU\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\*\UserChoice`, reads the
   raw last-write time through `RegQueryInfoKey`, and writes OS version/build, SID, timezone, input
   fields, and the observed Windows `Hash`.
3. Curate representative vectors into `TestData\UserChoiceGoldenVectors.json` with a unique `id`
   and note the capture source/build. Do not derive `expectedHash` with this repository's
   implementation.
