> Upstream acknowledgment: [KdotJPG][kdotjpg-source] created OpenSimplex Noise.
> [digitalshadow][digitalshadow-source] produced the refactored C# port used by
> VoxelEngine and this package. The port remains available under its original
> Unlicense and public-domain dedication.

# Supprocom.OpenSimplexNoise

`Supprocom.OpenSimplexNoise` supplies deterministic OpenSimplex Noise for C#.
The public `OpenSimplexNoise` type evaluates two-dimensional, three-dimensional,
and four-dimensional coordinates.

The parameterless constructor uses the current clock value as its seed. The
`OpenSimplexNoise(long seed)` constructor gives the same output for the same seed.
These constructors allocate managed arrays; the static API below does not.

## Installation

```shell
dotnet add package Supprocom.OpenSimplexNoise --version 0.1.6
```

## Example

```csharp
using Supprocom.OpenSimplexNoise;

var noise = new OpenSimplexNoise(123456);
var height = noise.Evaluate(12.5, -4.25);
var density = noise.Evaluate(12.5, -4.25, 8.0);
var sample = noise.Evaluate(12.5, -4.25, 8.0, 0.5);
```

Coordinates can go up to ±1.85 billion in 2D, ±1.43 billion in 3D and ±1.2 billion
in 4D. Beyond that, `Evaluate` throws instead of returning a wrong value.

## Allocation-free state

Use the static API when the sampling boundary cannot allocate managed memory.
The caller owns four permutation tables and one source scratch buffer. Each
buffer must contain at least 256 bytes, and the buffers must not overlap.

```csharp
using Supprocom.OpenSimplexNoise;

Span<byte> permutation = stackalloc byte[OpenSimplexNoise.PermutationTableLength];
Span<byte> permutation2D = stackalloc byte[OpenSimplexNoise.PermutationTableLength];
Span<byte> permutation3D = stackalloc byte[OpenSimplexNoise.PermutationTableLength];
Span<byte> permutation4D = stackalloc byte[OpenSimplexNoise.PermutationTableLength];
Span<byte> sourceScratch = stackalloc byte[OpenSimplexNoise.SourceScratchLength];

OpenSimplexNoise.Initialize(
    123456,
    permutation,
    permutation2D,
    permutation3D,
    permutation4D,
    sourceScratch);

var height = OpenSimplexNoise.Evaluate(permutation, permutation2D, 12.5, -4.25);
var density = OpenSimplexNoise.Evaluate(permutation, permutation3D, 12.5, -4.25, 8.0);
var sample = OpenSimplexNoise.Evaluate(permutation, permutation4D, 12.5, -4.25, 8.0, 0.5);
```

Initialization writes all five buffers. The source scratch buffer is not
required during evaluation. Successful initialization and evaluation do not
allocate managed memory.

## When not to use it

- You need OpenSimplex2 or another noise algorithm: this package implements the
  original OpenSimplex Noise only.
- You need to evaluate many points in one call, with SIMD or on a GPU: it
  evaluates one point per call, on the CPU.

## Building from source

```shell
dotnet test Supprocom.OpenSimplexNoise.slnx --configuration Release
```

## Commercial license

You can already use and fork everything for free under the AGPL-3.0.
The Supprocom Commercial License: use every Supprocom .NET library in closed-source products, while your subscription is ongoing.
Tiers, prices and checkout: https://supprocom.mkn8rn.com/

## License

Supprocom offers its combined work and modifications under your choice of the
Supprocom Commercial License 4.0 (see the [COMMERCIAL-LICENSE](COMMERCIAL-LICENSE)
file) or [AGPL-3.0-only](LICENSE). See [NOTICE](NOTICE) for the project notice and
source offer, and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for third-party
notices.

The digitalshadow source remains available under its original Unlicense and
public-domain dedication. Supprocom does not change that upstream license.

[digitalshadow-source]: https://gist.github.com/digitalshadow/134a3a02b67cecd72181
[kdotjpg-source]: https://gist.github.com/KdotJPG/b1270127455a94ac5d19
[repository]: https://github.com/Supprocom/OpenSimplexNoise
