# System.IO.Compression — provenance

**Source:** dotnet/runtime at v8.0.27 (`gc-experiment/dotnet-runtime-8.0`),
`src/libraries/System.IO.Compression/src/System/IO/Compression` and
`System.IO.Compression.ZipFile/src` (`ZipFile/`). The library's sources are the
same at v8.0.34, the last 8.0 servicing release.
**License:** MIT, © .NET Foundation and Contributors.
**Taken by:** `SharpCompress.props`, app tier (done/step223.md).

Files carry the upstream header only; every edit is marked in place with
`// SharpOS cut:`. `ZipArchive*`, `ZipBlocks`, `ZipHelper`, `ZipCustomStreams`
are byte-for-byte upstream.

## Changed

- `Interop.ZLib.SharpCompress.cs` — the seven `Interop.ZLib` functions over
  SharpCompress's managed zlib, in place of the native one.
- `ZLibNative*.cs` — error text and the `internalState` handle, for the managed
  zlib.
- `ZipFile.Create.SharpOS.cs` — directory enumeration without
  `FileSystemEnumerable`.
- `ZLibException` — serialization cut.
