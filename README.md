> Upstream acknowledgment: [KdotJPG][kdotjpg-source] created OpenSimplex Noise.
> [digitalshadow][digitalshadow-source] produced the refactored C# port used by
> VoxelEngine. This package uses its constants and gradient lists. The port remains
> available under its original Unlicense and public-domain dedication.

# Supprocom.OpenSimplexNoise

`Supprocom.OpenSimplexNoise` supplies deterministic OpenSimplex Noise for C#.
The public `OpenSimplexNoise` type evaluates two-dimensional, three-dimensional,
and four-dimensional coordinates.

The parameterless constructor uses the current clock value as its seed. The
`OpenSimplexNoise(long seed)` constructor gives the same output for the same seed.
An instance holds only its seed. Creating it allocates that one object;
successful evaluation allocates no managed memory. The first evaluation sets
aside about 0.7 MB of memory outside the managed heap, once for the whole
process; it makes nearby points faster.

It works with NativeAOT and trimming.

## Installation

```shell
dotnet add package Supprocom.OpenSimplexNoise
```

## Example

```csharp
using Supprocom.OpenSimplexNoise;

var noise = new OpenSimplexNoise(123456);
var height = noise.Evaluate(12.5, -4.25);
var density = noise.Evaluate(12.5, -4.25, 8.0);
var sample = noise.Evaluate(12.5, -4.25, 8.0, 0.5);
```

To evaluate many points in one call, pass a grid or a list:

```csharp
// A height map of 256 by 256 points, 0.02 apart. x changes fastest.
var map = new double[256 * 256];
noise.EvaluateGrid(0, 0, 0.02, 0.02, 256, 256, map);

// A list of points.
double[] x = [12.5, 13.1, 40.0];
double[] y = [-4.25, 0.5, 7.75];
var values = new double[x.Length];
noise.Evaluate(x, y, values);
```

Both work in 2D, 3D and 4D, give exactly the values of the single call and allocate no managed memory.

Coordinates up to ±1.85 billion in 2D, ±1.43 billion in 3D and ±1.2 billion in
4D always work. Further out, `Evaluate` returns the right value or throws.

Every value lies between -1 and 1. If you add up layers, the sum can go further:
five layers, each half as strong as the last, stay within ±1.94.

## Allocation-free state

Use the static API when the sampling boundary cannot allocate managed memory.
The caller owns four tables and one scratch buffer. Each buffer must contain at
least 256 bytes, and the buffers must not overlap.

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

The first table holds the seed. If this version's `Initialize` didn't fill it,
`Evaluate` throws an `ArgumentException`.

## When not to use it

- You need OpenSimplex2 or another noise algorithm: this package implements
  OpenSimplex Noise, based on the 2014 algorithm, only.
- You need the noise calculated on a GPU: it runs on the CPU.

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
Supprocom Commercial License 4.1 (see the [COMMERCIAL-LICENSE](COMMERCIAL-LICENSE)
file) or [AGPL-3.0-only](LICENSE). See [NOTICE](NOTICE) for the project notice and
source offer, and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for third-party
notices.

The digitalshadow source remains available under its original Unlicense and
public-domain dedication. Supprocom does not change that upstream license.

[digitalshadow-source]: https://gist.github.com/digitalshadow/134a3a02b67cecd72181
[kdotjpg-source]: https://gist.github.com/KdotJPG/b1270127455a94ac5d19
[repository]: https://github.com/Supprocom/OpenSimplexNoise
