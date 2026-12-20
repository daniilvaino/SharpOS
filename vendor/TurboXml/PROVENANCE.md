# TurboXml — vendored cut

**Upstream:** https://github.com/xoofx/TurboXml
**Version:** 2.2.0 — tag commit `bfc2532551` (2026-12-19), taken in step256 as
the upstream diff 2.1.0→2.2.0 over the cut below; first taken at 2.1.0
(`191fa69e89`, step229).
**License:** BSD-2-Clause (see [LICENSE](LICENSE)) — © Alexandre Mutel
**Purpose:** XML parsing in std, both tiers. First consumer — reading the
application manifest out of a PE image's resources, so an app's ABI record
travels inside the file instead of beside it.

A pull-free SAX parser: the caller implements `IXmlReadHandler` and receives
spans, so nothing is allocated per element or attribute. That shape is why this
one was taken rather than a port of `System.Xml` — the kernel reads a manifest
before the app runs, on a path where allocating is a cost and a risk both.

## Included

```
TurboXml/ICharProvider.cs        the source-of-characters seam
TurboXml/IXmlReadHandler.cs      the callback interface
TurboXml/SpanRange.cs            range test for vector loads (2.2.0)
TurboXml/StringCharProvider.cs   characters from a string
TurboXml/XmlChar.cs              character classification
TurboXml/XmlChar.Generated.cs    its tables (generated upstream)
TurboXml/XmlParser.cs            entry points
TurboXml/XmlParserInternal.cs    the parser
TurboXml/XmlThrowHelper.cs       error reporting
```

## Excluded

- `StreamCharProvider.cs` — needs `Stream` and an incremental UTF-8 decoder. A
  manifest is already a resource in memory when we get to it, so the string
  provider is the whole story.
- `TurboXml.csproj` — the sources are compiled into every image through
  `TurboXml.props`, which `std-no-runtime/Std.props` imports: part of std on
  both tiers, the kernel and apps.

## What std gained for 2.2.0

`MemoryExtensions.ContainsAnyExcept` with two values, three values and a span
of values (the parser's `RejectFragments` check), as BCL. The character
reference path keeps its `Rune` cut (below the `SharpOS cut:` there) and takes
2.2.0's `[WFC: Legal Character]` check by hand.

## Not cut: the SIMD paths

The parser scans with `Vector128`/`Vector256`, and those blocks are **kept as
written**. Vector types now live in our std (`std-no-runtime/Runtime/
Intrinsics/`, ported from dotnet/runtime v8.0), and ILC turns them into real
instructions — confirmed on all three tiers before this library was brought in.

`Vector256.IsHardwareAccelerated` folds to false, since AVX is not in the target
instruction set and its register state is not saved across our context switches.
ILC removes those branches, and the parser drops to the `Vector128` path on its
own — the code above it is unchanged.

## Tables and the cctor trap

`XmlChar.Generated.cs` holds its classification tables as
`static ReadOnlySpan<byte> => [...]`, which the C# compiler lowers to a blob in
the image with no class constructor. That is the one shape that survives here
(limits §1); a `static readonly byte[]` of the same data would fault on first
use.
