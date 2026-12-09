using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kanban.P2P.Client;

namespace Kanban.P2P.Cli;

internal sealed partial class FakeBoard(string name, string runnerPeerId)
{
    private readonly object gate = new();
    private readonly Dictionary<string, List<CardDto>> columns = new()
    {
        ["backlog"] = [NewCard("backlog", "fix-login.md", "Fix login", "Reproduce the login failure.")],
        ["doing"] = [],
        ["blocked"] = [],
        ["done"] = [],
    };
    private long revision = 1;

    public event Action<string>? Changed;

    public object Execute(string method, JsonElement args)
    {
        if (args.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object))
            throw Invalid("The params value must be an object.");

        lock (gate)
        {
            return method switch
            {
                "hello" => new HelloResult(1, name, runnerPeerId, "kanban-fake/1.0"),
                "board.get" => new BoardSnapshot(name, Revision, columns
                    .Select(column => new ColumnDto(column.Key, char.ToUpperInvariant(column.Key[0]) + column.Key[1..],
                        column.Value.Select(card => card with { Markdown = null }).ToArray()))
                    .ToArray()),
                "card.get" => FindCard(RequiredString(args, "id")).Card,
                "card.move" => Move(args),
                "card.create" => Create(args),
                "card.update" => Update(args),
                "card.comment" => Comment(args),
                "card.log" => Log(args),
                _ => throw new KanbanRpcException("unsupported", $"Unknown method {method}."),
            };
        }
    }

    private string Revision => revision.ToString("x", CultureInfo.InvariantCulture);

    private CardDto Move(JsonElement args)
    {
        (List<CardDto> from, int index, CardDto card) = FindCard(RequiredString(args, "id"));
        string target = RequiredString(args, "toColumn");
        CardDto moved = MoveCard(from, index, card, target, OptionalIndex(args, "index"));
        return RecordChange(moved);
    }

    private CardDto Create(JsonElement args)
    {
        string column = OptionalString(args, "column") ?? "backlog";
        List<CardDto> cards = FindColumn(column);
        string title = RequiredString(args, "title").Trim();
        int? index = OptionalIndex(args, "index");
        string stem = Slugify(title);
        string fileName = UniqueFileName(stem.Length > 0 ? stem : "new-ticket", cards);
        CardDto card = NewCard(column, fileName, title, OptionalString(args, "description") ?? "") with
        {
            Tags = OptionalTags(args) ?? [],
            Project = OptionalString(args, "project") ?? "",
            Model = OptionalString(args, "model") ?? "",
        };
        CardDto created = WithMarkdown(card);
        cards.Insert(Math.Min(index ?? cards.Count, cards.Count), created);
        return RecordChange(created);
    }

    private CardDto Update(JsonElement args)
    {
        (List<CardDto> cards, int index, CardDto card) = FindCard(RequiredString(args, "id"));
        string? title = OptionalString(args, "title")?.Trim();
        if (title == "")
            throw Invalid("The title must be a nonempty string.");
        CardDto updated = WithMarkdown(card with
        {
            Title = title ?? card.Title,
            Description = OptionalString(args, "description") ?? card.Description,
            Tags = OptionalTags(args) ?? card.Tags,
            Project = OptionalString(args, "project") ?? card.Project,
            Model = OptionalString(args, "model") ?? card.Model,
            ModifiedAtUtc = DateTimeOffset.UtcNow,
        });
        cards[index] = updated;
        return RecordChange(updated);
    }

    private CardDto Comment(JsonElement args)
    {
        (List<CardDto> cards, int index, CardDto card) = FindCard(RequiredString(args, "id"));
        string text = RequiredString(args, "text");
        string author = OptionalString(args, "author") ?? "mobile";
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string when = now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        string reply = $"### Reply ({author}, {when} UTC)\n{text}";
        CardDto updated = WithMarkdown(card with
        {
            Comments = card.Comments.Length == 0 ? reply : $"{card.Comments}\n\n{reply}",
            ModifiedAtUtc = now,
        });
        if (card.Column is "blocked" or "done")
            return RecordChange(MoveCard(cards, index, updated, "backlog", null));

        cards[index] = updated;
        return RecordChange(updated);
    }

    private CardLog Log(JsonElement args)
    {
        FindCard(RequiredString(args, "id"));
        OptionalIndex(args, "maxBytes");
        return new CardLog("", null);
    }

    private CardDto MoveCard(List<CardDto> from, int index, CardDto card, string target, int? targetIndex)
    {
        List<CardDto> to = FindColumn(target);
        if (card.Active && card.Column == "doing" && target != "doing")
            throw new KanbanRpcException("conflict", "The card's agent is active.");
        if (to != from && HasFileName(to, card.FileName))
            throw new KanbanRpcException("conflict", $"A card named {card.FileName} already exists in {target}.");

        CardDto moved = card with
        {
            Id = $"{target}/{card.FileName}",
            Column = target,
            ModifiedAtUtc = DateTimeOffset.UtcNow,
        };
        from.RemoveAt(index);
        to.Insert(Math.Min(targetIndex ?? to.Count, to.Count), moved);
        return moved;
    }

    private CardDto RecordChange(CardDto card)
    {
        revision++;
        Changed?.Invoke(Revision);
        return card;
    }

    private List<CardDto> FindColumn(string column) => columns.TryGetValue(column, out List<CardDto>? cards)
        ? cards : throw new KanbanRpcException("not_found", $"No column {column}.");

    private (List<CardDto> Cards, int Index, CardDto Card) FindCard(string id)
    {
        int slash = id.IndexOf('/');
        if (slash > 0 && columns.TryGetValue(id[..slash], out List<CardDto>? cards))
        {
            int index = cards.FindIndex(card => card.Id == id);
            if (index >= 0)
                return (cards, index, cards[index]);
        }
        throw new KanbanRpcException("not_found", $"No card {id}.");
    }

    private static CardDto NewCard(string column, string fileName, string title, string description) =>
        WithMarkdown(new CardDto($"{column}/{fileName}", column, fileName, title, [], "", "", "", null, "",
            description, "", "", false, DateTimeOffset.UtcNow, null));

    private static CardDto WithMarkdown(CardDto card)
    {
        StringBuilder text = new();
        text.Append("# ").AppendLine(card.Title).AppendLine()
            .Append("Tags: ").AppendLine(string.Join(", ", card.Tags))
            .Append("Project: ").AppendLine(card.Project)
            .Append("Model: ").AppendLine(card.Model)
            .Append("Agent: ").AppendLine(card.Agent)
            .Append("Repo: ").AppendLine(card.Repo).AppendLine()
            .AppendLine("## Description").AppendLine(card.Description).AppendLine()
            .AppendLine("## Comments").AppendLine(card.Comments);
        if (card.Report.Length > 0)
            text.AppendLine().AppendLine("### Report").AppendLine(card.Report);
        return card with { Markdown = text.ToString() };
    }

    private static bool HasFileName(List<CardDto> cards, string fileName) =>
        cards.Exists(card => string.Equals(card.FileName, fileName, StringComparison.OrdinalIgnoreCase));

    private static string Slugify(string title)
    {
        StringBuilder stem = new();
        bool separator = false;
        foreach (Rune rune in title.Normalize().ToLowerInvariant().EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune))
            {
                if (separator)
                    stem.Append('-');
                stem.Append(rune);
                separator = false;
            }
            else
            {
                separator = stem.Length > 0;
            }
        }
        return stem.ToString();
    }

    private static string UniqueFileName(string stem, List<CardDto> cards)
    {
        string fileName = $"{stem}.md";
        if (!HasFileName(cards, fileName))
            return fileName;

        Match numberedStem = NumberedStem().Match(stem);
        int width = 0;
        long counter = 2;
        if (numberedStem.Success && long.TryParse(numberedStem.Groups[2].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out long suffix) && suffix < long.MaxValue)
        {
            stem = numberedStem.Groups[1].Value;
            width = numberedStem.Groups[2].Length;
            counter = suffix + 1;
        }

        do
        {
            fileName = $"{stem}-{counter.ToString(CultureInfo.InvariantCulture).PadLeft(width, '0')}.md";
            if (!HasFileName(cards, fileName))
                return fileName;
        } while (counter++ < long.MaxValue);
        throw new KanbanRpcException("conflict", "Could not choose a unique card file name.");
    }

    private static string RequiredString(JsonElement args, string name)
    {
        string? value = OptionalString(args, name);
        if (string.IsNullOrWhiteSpace(value))
            throw Invalid($"The {name} field must be a nonempty string.");
        return value;
    }

    private static string? OptionalString(JsonElement args, string name)
    {
        JsonElement value = ReadProperty(args, name);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.String)
            throw Invalid($"The {name} field must be a string.");
        return value.GetString();
    }

    private static int? OptionalIndex(JsonElement args, string name)
    {
        JsonElement value = ReadProperty(args, name);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int index) || index < 0)
            throw Invalid($"The {name} field must be a nonnegative integer.");
        return index;
    }

    private static string[]? OptionalTags(JsonElement args)
    {
        JsonElement value = ReadProperty(args, "tags");
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array)
            throw Invalid("The tags field must be an array of strings.");
        List<string> tags = [];
        foreach (JsonElement tag in value.EnumerateArray())
        {
            if (tag.ValueKind != JsonValueKind.String)
                throw Invalid("The tags field must be an array of strings.");
            tags.Add(tag.GetString()!);
        }
        return tags.ToArray();
    }

    private static JsonElement ReadProperty(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out JsonElement value) ? value : default;

    private static KanbanRpcException Invalid(string message) => new("invalid_params", message);

    [GeneratedRegex(@"^(.+)-([0-9]+)$")]
    private static partial Regex NumberedStem();
}
