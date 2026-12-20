using EmpireManager.Models;

namespace EmpireManager.Services;

/// <summary>
/// Matching helpers for the "Name@World" exclusion lists (preparation, stock, buy).
/// </summary>
public static class CharacterFilter
{
    /// <summary>
    /// Whether an entry matches a character: "Name@World" matches exactly, a plain name is
    /// kept working for older entries and matches every world.
    /// </summary>
    public static bool Matches(string name, string world, string entry)
        => entry.Contains('@')
            ? entry.Equals($"{name}@{world}", StringComparison.OrdinalIgnoreCase)
            : entry.Equals(name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the character is covered by any entry of the list.</summary>
    public static bool IsExcluded(SubmarineCharacter character, IEnumerable<string> entries)
        => entries.Any(entry => Matches(character.Name, character.World, entry));

    /// <summary>Returns the characters that are not excluded by the list.</summary>
    public static List<SubmarineCharacter> Exclude(
        IEnumerable<SubmarineCharacter> characters, IEnumerable<string> entries)
    {
        var list = entries as IList<string> ?? entries.ToList();
        return characters.Where(character => !IsExcluded(character, list)).ToList();
    }
}
