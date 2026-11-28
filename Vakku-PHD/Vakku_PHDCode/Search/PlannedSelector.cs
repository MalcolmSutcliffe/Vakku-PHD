using System.Text.Json;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.TestSupport;

namespace Vakku_PHD.Vakku_PHDCode.Search;

/// <summary>
/// Answers the card choices a play asks for (Survivor's discard, True Grit's exhaust) with the cards the search planned, in order. A choice the
/// plan does not cover, or whose card is not on offer, is answered with the first options, as before.
/// </summary>
public class PlannedSelector : ICardSelector
{
    private record Pick(string Id, bool Upgraded);
    private static readonly List<Pick> Plan = new();

    /// <summary>The picks of the search's answer (its "plan"), for the play about to be made.</summary>
    public static void SetPlan(JsonElement stats, Dictionary<string, object?> state, JsonElement action)
    {
        _state = state; _action = action.Clone();
        Plan.Clear();
        if (stats.ValueKind != JsonValueKind.Object || !stats.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Array) return;
        foreach (var pick in plan.EnumerateArray())
            Plan.Add(new Pick(pick.GetProperty("id").GetString() ?? "", pick.TryGetProperty("upgraded", out var u) && u.ValueKind == JsonValueKind.True));
    }

    public static void ClearPlan() { Plan.Clear(); _state = null; }

    private static Dictionary<string, object?>? _state;      // what the play being made was searched from, for a pick the plan does not cover
    private static JsonElement _action;

    public async Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
    {
        var offered = options.ToList();
        var chosen = new List<CardModel>();
        string how = "plan";
        while (Plan.Count > 0 && chosen.Count < maxSelect)
        {
            var want = Plan[0];
            var card = offered.FirstOrDefault(c => !chosen.Contains(c) && SameCard(c, want));
            if (card == null) break;
            Plan.RemoveAt(0);
            chosen.Add(card);
        }
        if (chosen.Count == 0 && _state != null && offered.Count > 1 && maxSelect >= 1)
        {
            // the plan does not cover this pick (the options were drawn at random, Seeker Strike): ask the search, with the cards on the screen
            var shown = offered.Select(c => new Dictionary<string, object?> { ["id"] = c.Id.Entry, ["is_upgraded"] = c.IsUpgraded, ["name"] = c.Id.Entry }).ToList();
            how = "search";
            var picks = await SidecarClient.Choose(_state, _action, shown, ModSettings.Current);
            foreach (var (id, upgraded) in picks ?? new())
            {
                var card = offered.FirstOrDefault(c => !chosen.Contains(c) && SameCard(c, new Pick(id, upgraded)));
                if (card != null && chosen.Count < maxSelect) chosen.Add(card);
            }
            if (chosen.Count == 0) { chosen = offered.Take(maxSelect).ToList(); how = "first options (search had no answer)"; }
            else foreach (var card in offered) if (chosen.Count < minSelect && !chosen.Contains(card)) chosen.Add(card);
        }
        else if (chosen.Count == 0)
            { chosen = offered.Take(maxSelect).ToList(); how = _state == null ? "first options (no play in progress)" : "first options"; }                      // no plan for this choice, or its card is not on offer: the first options
        else
            foreach (var card in offered)
                if (chosen.Count < minSelect && !chosen.Contains(card)) chosen.Add(card);
        string note = $"pick screen [{string.Join(", ", offered.Select(c => c.Id.Entry))}] min={minSelect} max={maxSelect}: took [{string.Join(", ", chosen.Select(c => c.Id.Entry))}] by {how}";
        MainFile.Logger.Info(note);
        LastFight.Event(note);
        return chosen;
    }

    public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
        => new CardRewardSelection { card = options.FirstOrDefault()?.Card };

    private static bool SameCard(CardModel card, Pick pick) =>
        string.Equals(card.Id.Entry, pick.Id, StringComparison.OrdinalIgnoreCase) && card.IsUpgraded == pick.Upgraded;
}
