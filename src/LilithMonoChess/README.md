# Chess rules for Unity Mono

Build `LilithMonoChess.csproj` in Release with the repository SDK. The project produces `ChessLibrary.dll` and `Ardalis.SmartEnum.dll` for .NET Framework 4.7.2. Both must be built together. Their only platform dependencies are mscorlib, System and System.Core. Each library embeds its MIT license.

| NuGet source version | Pinned upstream C# sources | Assembly version |
| --- | --- | --- |
| Gera.Chess 1.1.1 | [ChessLibrary](https://github.com/Geras1mleo/Chess/tree/a59d2ca4128aba565fe6dc9e8b73eefbb9d8bbd3/ChessLibrary) | 1.1.0.0 |
| Ardalis.SmartEnum 2.0.1 | [src/SmartEnum](https://github.com/ardalis/SmartEnum/tree/aeb2e99c731b581667aa1b4957e16d55ac5467ba/src/SmartEnum) | 1.0.8.0 |

SmartEnum source is unchanged. ChessLibrary uses arrays and strings for FEN and SAN, numbered regex groups, explicit list indices, tuple hashing and a separate static move parser. Local attributes provide compiler metadata. Local project files retain the assembly identities of the published NuGet binaries and use distinct package IDs so the test can reference the original packages independently.

The dual-target `tests/LilithMonoChessChecks` executable links the original game adapter. Run its net8.0 build against the unmodified NuGet packages and its net472 build under Unity Mono. Both verify the same sorted legal moves, FEN, checks and results, including special moves and claimable versus automatic draws. The fixture digest is pinned in the test.
