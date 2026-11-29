using System.Text;
using System.Text.Json.Nodes;

/// <summary>One thing to do in a free talk, as the player has it in their list.</summary>
public sealed record TalkTask(string Id, string Text, string? Check, string? Tell, string Idea);
/// <summary>A word the character may use, and what it means.</summary>
public sealed record TalkWord(string W, string Meaning);
/// <summary>A line of the talk so far: the player's (`user`) or the character's (`assistant`).</summary>
public sealed record TalkTurn(string Role, string Content);
/// <summary>Asking again: the reply had words the player can't know; what was already said aloud stays.</summary>
public sealed record TalkAgain(string[] Strange, string[] Spoken);

/// <summary>
/// A free talk's next line, asked for by the app: the talk's own content and
/// the talk so far, never instructions. The instructions are written here.
/// </summary>
public sealed class TalkRequest
{
    public string World { get; set; } = "";
    public string Who { get; set; } = "";
    public string[] People { get; set; } = [];
    public string Moment { get; set; } = "";
    public string Knows { get; set; } = "";
    public string? Holds { get; set; }
    /// <summary>Where the talk is set and who the visitor is, from the world's own file (else the language's default world).</summary>
    public string? Setting { get; set; }
    /// <summary>How the place's own name is to be written: "the town's name (Yúnlái)".</summary>
    public string? TownName { get; set; }
    public string[] Examples { get; set; } = [];
    public TalkTask[] Tasks { get; set; } = [];
    public TalkWord[] Words { get; set; } = [];
    public string[] Done { get; set; } = [];
    public TalkTurn[] Turns { get; set; } = [];
    public int Quiet { get; set; }
    public TalkAgain? Again { get; set; }
    /// <summary>Who the world is for: how many of the test's levels the visitor knows already (0, a complete beginner; Chinese 1 to 6 are HSK 1 to 6 and 7 is HSK 7–9; Japanese 1 to 5 are JLPT N5 to N1).</summary>
    public int Level { get; set; }
    public bool Stream { get; set; }
}

/// <summary>
/// How a character is played in a free talk: the instructions, the note for
/// this turn, the answer's shape. Kept on the server, out of the app.
/// </summary>
public static class TalkPrompt
{
    private sealed record Setting(string Place, string Language, string Script, string Romanised, string Kind, string Town);

    private static readonly Dictionary<string, Setting> Settings = new()
    {
        ["zh"] = new(
            "in Yúnlái, a little town at the top of a mountain railway in China. The visitor is the young helper who has come to work at Grandma Lin's inn.",
            "Chinese", "in simplified characters", "pinyin", "not one character", "the town's name (Yúnlái)"),
        ["ja"] = new(
            "in Morino, a little mountain village of old thatched farmhouses in Japan, at the end of a small local railway. The visitor is the young helper who has come to bring Tanaka-san's old farmhouse back to life as a guesthouse (a minshuku), with Hana from the village office.",
            "Japanese", "written exactly as given (kanji and kana)", "romaji", "not one character, kana or kanji", "the village's name (Morino)"),
    };

    public static bool Knows(string world) => Settings.ContainsKey(world);

    public static string Instructions(TalkRequest r)
    {
        var s = Settings[r.World];
        var glossed = string.Join(", ", r.Words.Select(w => $"{w.W} ({w.Meaning})"));
        var tasks = r.Tasks.Select(t =>
        {
            var state = r.Done.Contains(t.Id) ? "DONE" : "to do";
            var counts = !string.IsNullOrEmpty(t.Tell)
                ? $"Something for them to find out by asking. Keep it to yourself until they ask about it (or ask something close to it), or you've asked them about it and they've answered: don't bring it up out of nowhere or hint at it. Then tell it plainly, in your own words: {t.Tell} Counts when your reply tells it."
                : $"Counts when: {t.Check ?? "undefined"}";
            return $"- [{t.Id}] ({state}) {t.Text} {counts}";
        });
        var who = string.IsNullOrEmpty(r.Who) ? "someone" : r.Who;
        var holds = string.IsNullOrEmpty(r.Holds) ? "" : r.Holds + "\n";
        var sb = new StringBuilder(TalkSafety.Rules);
        sb.Append($"You are {who} {r.Setting ?? s.Place}\n\n");
        sb.Append($"Right now: {r.Moment}\n\n");
        sb.Append("Speak only your next reply: one to three short sentences, under 40 words, like the lines below. No em dashes, and no describing your own actions. Answer what they just said first, and follow a thread before changing the subject. Ask a question now and then, not every time.\n\n");
        sb.Append(Language(r, s, glossed));
        sb.Append("Never point out which words they used: just answer what they meant. If they used a word a little wrong, use the right word naturally in your answer, without pointing it out.\n\n");
        sb.Append($"What you know and may talk about. Stick to it, and invent nothing else about the story or the people in it:\n{r.Knows}\n\n");
        sb.Append($"What the visitor is here to do. They have this list; never mention it.\n{string.Join("\n", tasks)}\n");
        sb.Append("Let the talk get there in its own time. If it drifts, give them an easy opening toward the first one still to do (ask about something close to it), but never do it for them or say it for them.\n");
        sb.Append($"{holds}Never wrap the talk up, say goodbye, or move the story on: what happens next is written.\n\n");
        sb.Append($"Lines in your voice:\n{string.Join("\n", r.Examples.Select(e => $"• \"{e}\""))}\n\n");
        sb.Append("Answer with JSON: {\"done\": the ids of tasks done in this turn, usually none: by the visitor's last message, or, for something to find out, by your reply telling it. Never one marked DONE. \"reply\": your words}. If that leaves no task to do, make your reply one short reaction to what they said, under 15 words: the written ending follows straight on.");
        return sb.ToString();
    }

    /// <summary>A level's name: "HSK 4", "JLPT N3".</summary>
    private static string LevelName(string world, int n) => world == "ja" ? $"JLPT N{6 - n}" : n >= 7 ? "HSK 7–9" : $"HSK {n}";

    /// <summary>
    /// How much of the reply is in the language, by who the world is for (the app's engine/levels.ts): a beginner's
    /// is English with a word or two of theirs in it; from HSK 3 (JLPT N4), it's in the language, at their level.
    /// Chinese only for now: the app checks a Japanese reply's words against its glossary alone (the lists haven't
    /// the inflected forms), so a Japanese world is spoken to as a beginner's whatever its level.
    /// </summary>
    private static string Language(TalkRequest r, Setting s, string glossed)
    {
        var level = r.World == "zh" ? Math.Max(0, Math.Min(7, r.Level)) : 0;
        var names = $"names ({string.Join(", ", r.People)}) and {r.TownName ?? s.Town} as they're given here, numbers in digits";
        if (level >= (r.World == "ja" ? 2 : 3))
        {
            var at = LevelName(r.World, level);
            return $"Language: the visitor knows {s.Language} up to {at}. Speak in {s.Language}, {s.Script}, using only words at {at} or below, and these words they're learning, each where its meaning, in brackets, fits: {glossed}. " +
                $"Where you'd need a word above {at} that isn't one of these, say that one word in English instead; never a whole phrase or sentence of English. No {s.Romanised} and no translation. Natural, everyday {s.Language}, the way you'd really say it to them; {names}. ";
        }
        if (level == 2 || (level == 1 && r.World == "ja"))
        {
            var at = LevelName(r.World, level);
            return $"Language: the visitor knows a little {s.Language} ({at}). Say short, simple sentences in {s.Language}, {s.Script}, using only words at {at} or below and these words they're learning, each where its meaning, in brackets, fits: {glossed}. " +
                $"Say anything harder in English. No {s.Romanised} and no translation; {names}. ";
        }
        var everyday = level == 1 ? $"Besides these, very common {LevelName(r.World, 1)} words (我们, 很, 这个, 好) may come in where they fit naturally. " : "";
        return $"Language: the visitor is just starting {s.Language}. Write in English, and work in one or two of these {s.Language} words, {s.Script}, with no {s.Romanised} or translation after them. " +
            $"Each goes only where its English meaning, in brackets, fits exactly: read the sentence with that English in its place, and if it sounds wrong, write the English instead: {glossed}. {everyday}" +
            $"No other {s.Language} at all, {s.Kind}: names ({string.Join(", ", r.People)}) and {r.TownName ?? s.Town} in English, numbers in digits. " +
            $"At most three {s.Language} words in a reply, each on its own in a sentence that would read as natural English with its English meaning there instead; never two {s.Language} words side by side as if they made a {s.Language} phrase. ";
    }

    /// <summary>A note for this turn: an idea sent as it is does its task; after a few quiet turns, an opening toward the next.</summary>
    public static string? Note(TalkRequest r)
    {
        var said = r.Turns.LastOrDefault(t => t.Role == "user")?.Content ?? "";
        var open = r.Tasks.Where(t => !r.Done.Contains(t.Id)).ToList();
        var idea = open.FirstOrDefault(t => t.Idea.Trim().ToLowerInvariant() == said.Trim().ToLowerInvariant());
        if (idea is not null)
            return $"Their last message does [{idea.Id}]: put it in \"done\".{(string.IsNullOrEmpty(idea.Tell) ? "" : $" Tell it in this reply: {idea.Tell}")}";
        if (r.Quiet >= 3 && open.Count > 0)
            return !string.IsNullOrEmpty(open[0].Tell)
                ? $"They seem a little stuck. In this reply, give them an easy opening to ask about it, without telling it: {open[0].Text}"
                : $"They seem a little stuck. In this reply, give them an easy opening toward: {open[0].Text}";
        return null;
    }

    /// <summary>Asking again, without the words the player can't know.</summary>
    public static string? Again(TalkRequest r)
    {
        if (r.Again is null) return null;
        var keep = r.Again.Spoken.Length > 0 ? $" You've already said this aloud, so start with exactly it: \"{string.Join(" ", r.Again.Spoken)}\"" : "";
        if (r.World == "zh" && r.Level >= 3) return $"Say that again without {string.Join(", ", r.Again.Strange)}: those are above {LevelName(r.World, r.Level)}. Use simpler words, or English for that one word.{keep}";
        return $"Say that again with no {Settings[r.World].Language} except these words, each only where its meaning fits: {string.Join(", ", r.Words.Select(w => w.W))}. Not {string.Join(", ", r.Again.Strange)}.{keep}";
    }

    /// <summary>What the model is sent: the instructions, the talk so far, and this turn's notes.</summary>
    public static JsonArray Input(TalkRequest r)
    {
        var input = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = Instructions(r) } };
        foreach (var t in r.Turns) input.Add(new JsonObject { ["role"] = t.Role, ["content"] = t.Content });
        if (Note(r) is string note) input.Add(new JsonObject { ["role"] = "system", ["content"] = note });
        if (Again(r) is string again) input.Add(new JsonObject { ["role"] = "system", ["content"] = again });
        return input;
    }

    /// <summary>The answer's shape: which tasks are done (first, so the reply knows if it ends the talk), and the reply.</summary>
    public static JsonObject Schema(TalkRequest r) => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["done"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(r.Tasks.Select(t => (JsonNode)t.Id).ToArray()) } },
            ["reply"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("done", "reply"),
        ["additionalProperties"] = false,
    };

    /// <summary>What's wrong with a request, if anything: a talk's size, never a general prompt.</summary>
    public static string? Problem(TalkRequest r)
    {
        static bool Long(string? s, int max) => s is not null && s.Length > max;
        if (!Knows(r.World)) return "Unknown world.";
        if (string.IsNullOrWhiteSpace(r.Who) || Long(r.Who, 60)) return "Who is missing or too long.";
        if (r.People.Length > 40 || r.People.Any(p => Long(p, 60))) return "Too many people.";
        if (Long(r.Moment, 3000) || Long(r.Knows, 4000) || Long(r.Holds, 1500) || Long(r.Setting, 1000) || Long(r.TownName, 200)) return "The talk's setting is too long.";
        if (r.Examples.Length > 20 || r.Examples.Any(e => Long(e, 400))) return "Too many example lines.";
        if (r.Tasks.Length is 0 or > 10 || r.Tasks.Any(t => string.IsNullOrWhiteSpace(t.Id) || Long(t.Id, 40) || Long(t.Text, 300) || Long(t.Check, 600) || Long(t.Tell, 600) || Long(t.Idea, 300)))
            return "The talk's tasks are missing or too long.";
        if (r.Words.Length > 800 || r.Words.Any(w => Long(w.W, 20) || Long(w.Meaning, 80))) return "Too many words.";
        if (r.Turns.Length is 0 or > 80 || r.Turns.Any(t => (t.Role != "user" && t.Role != "assistant") || Long(t.Content, 800)))
            return "The talk so far is missing, too long, or has a line that isn't the player's or the character's.";
        if (r.Again is { } a && (a.Strange.Length > 20 || a.Spoken.Length > 20 || a.Strange.Any(x => Long(x, 40)) || a.Spoken.Any(x => Long(x, 400))))
            return "Asking again with too much.";
        return null;
    }
}
