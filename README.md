> Upstream acknowledgment: [KdotJPG][kdotjpg-source] created OpenSimplex Noise.
> [digitalshadow][digitalshadow-source] produced the refactored C# port used by
> VoxelEngine. This package uses its constants and gradient lists. The port remains
> available under its original Unlicense and public-domain dedication.

# Supprocom.OpenSimplexNoise

`Supprocom.OpenSimplexNoise` supplies deterministic OpenSimplex Noise for C#.
The public `OpenSimplexNoise` type evaluates two-dimensional, three-dimensional,
and four-dimensional coordinates.

The same seed always gives the same noise. An instance holds only its seed, so
make one and pass it along. Evaluating allocates no managed memory. The first
evaluations set aside at most about 0.8 MB of memory outside the managed heap,
once for the whole process; it makes nearby points faster.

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
