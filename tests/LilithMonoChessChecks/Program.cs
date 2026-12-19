using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Chess;
using LilithTextInjector;

// Compile this identical adapter and corpus against both engines. The digest
// covers each legal move list and resulting position, not only the node counts.
internal static class Program
{
    private static readonly StringBuilder Trace = new();
    private static int positions;

    private static void Require(bool ok, string context)
    {
        if (!ok) throw new InvalidOperationException(context);
    }

    private static void Record(ChessRules game)
    {
        positions++;
        Trace.Append(game.Fen).Append('|').Append(game.InCheck).Append('|').Append(game.Result)
            .Append('|').Append(string.Join(",", game.LegalMoves.OrderBy(m => m, StringComparer.Ordinal))).Append('\n');
    }

    private static void Play(ChessRules game, string uci)
    {
        Require(game.TryMove(uci, game.Revision), uci + " at " + game.Fen);
        Record(game);
    }

    private static int Perft(ChessRules game, int depth)
    {
        if (depth == 0) return 1;
        var count = 0;
        foreach (var move in game.LegalMoves.OrderBy(m => m, StringComparer.Ordinal))
        {
            var next = new ChessRules(game.Fen);
            Play(next, move);
            count += Perft(next, depth - 1);
        }
        return count;
    }

    private static void Main()
    {
        var game = new ChessRules();
        Require(!game.TryMove("e2e5", 0) && !game.TryMove("e2e4", 1) && game.Fen == ChessRules.InitialFen, "stale or illegal");
        Require(Perft(game, 3) == 8902, "initial perft");
        Require(Perft(new ChessRules("r3k2r/p1ppqpb1/bn2pnp1/3PN3/1p2P3/2N2Q1p/PPPBBPPP/R3K2R w KQkq - 0 1"), 2) == 2039, "Kiwipete perft");
        Require(Perft(new ChessRules("8/2p5/3p4/KP5r/1R3p1k/8/4P1P1/8 w - - 0 1"), 2) == 191, "endgame perft");

        game = new ChessRules("r3k2r/8/8/3pP3/8/8/8/R3K2R w KQkq d6 0 1");
        Play(game, "e5d6");
        Require(game.PieceAt(35) == '.' && game.PieceAt(43) == 'P', "en passant");
        Play(game, "e8g8");
        Play(game, "e1c1");
        Require(game.PieceAt(61) == 'r' && game.PieceAt(62) == 'k' && game.PieceAt(3) == 'R' && game.PieceAt(2) == 'K', "castling");
        foreach (var promotion in "qrbn")
        {
            game = new ChessRules("7k/P7/8/8/8/8/8/7K w - - 0 1");
            Require(!game.TryMove("a7a8", 0), "promotion without choice");
            Play(game, "a7a8" + promotion);
            Require(game.PieceAt(56) == char.ToUpperInvariant(promotion), "promotion");
        }

        game = new ChessRules();
        foreach (var move in new[] { "f2f3", "e7e5", "g2g4", "d8h4" }) Play(game, move);
        Require(game.InCheck && game.Result == ChessResult.PinkMate, "mate");
        Require(new ChessRules("7k/5Q2/6K1/8/8/8/8/8 b - - 0 1").Result == ChessResult.Stalemate, "stalemate");
        game = new ChessRules();
        for (var i = 0; i < 4; i++)
        {
            foreach (var move in new[] { "g1f3", "g8f6", "f3g1", "f6g8" }) Play(game, move);
            if (i == 1) Require(game.CanClaimDraw && game.Result == ChessResult.None, "threefold");
        }
        Require(game.Result == ChessResult.FivefoldDraw, "fivefold");
        var board = new ChessBoard();
        foreach (var san in new[] { "e4", "e5", "Nf3", "Nc6", "Bb5", "a6", "Ba4", "Nf6", "O-O" })
        {
            var parsed = board.ParseFromSan(san, true);
            Require(parsed.San == san && new Move(parsed.ToString()).ToString() == parsed.ToString(), "parse " + san);
            Require(board.Move(parsed), "play " + san);
            Trace.Append(board.ToFen()).Append('\n');
        }
        using var sha = SHA256.Create();
        var digest = BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(Trace.ToString()))).Replace("-", "");
        Console.WriteLine($"{positions} positions, SHA256 {digest}");
        // Baseline from the unmodified Gera.Chess 1.1.1 NuGet assembly.
        Require(positions == 11641 && digest == "E31002D814EE99549BFA9D5079C2BD616512D0D51234561D3098AD5C7B116A34", "engine parity");
    }
}
