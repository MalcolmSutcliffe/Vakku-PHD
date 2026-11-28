using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Vfx;
using MegaCrit.Sts2.Core.Helpers;

namespace Vakku_PHD.Vakku_PHDCode.Search;

/// <summary>The Whispering Earring plays its opening cards with the search instead of left to right. Any failure plays the vanilla card.</summary>
[HarmonyPatch(typeof(WhisperingEarring), nameof(WhisperingEarring.AfterAutoPrePlayPhaseEnteredLate))]
public static class EarringPlayPatch
{
    private const int MaxCards = 13;

    public static bool Prefix(WhisperingEarring __instance, PlayerChoiceContext choiceContext, Player player, ref Task __result)
    {
        __result = Run(__instance, choiceContext, player);
        return false;
    }

    private static async Task Run(WhisperingEarring earring, PlayerChoiceContext choiceContext, Player player)
    {
        if (player != earring.Owner) return;
        var settings = ModSettings.Current;
        var combatState = player.Creature.CombatState;
        if (combatState == null) return;
        if (!settings.EveryTurn && earring.Owner.PlayerCombatState.TurnNumber > 1) return;

        earring.Flash();
        int startTurnAtEntry = earring.Owner.PlayerCombatState.TurnNumber;
        LastFight.Begin(combatState);
        int cardsPlayed = 0;
        bool hitCap;
        var thinking = new Thinking(earring.Owner.Creature, settings.ThinkingBubble);
        using (CardSelectCmd.PushSelector(new PlannedSelector()))
        {
            int startTurn = earring.Owner.PlayerCombatState.TurnNumber;
            bool searchWorks = true;
            for (; cardsPlayed < MaxCards; cardsPlayed++)
            {
                if (CombatManager.Instance.IsOverOrEnding) break;
                if (CombatManager.Instance.IsPlayerReadyToEndTurn(player)) break;
                if (earring.Owner.PlayerCombatState.TurnNumber != startTurn) break;
                var pile = PileType.Hand.GetPile(earring.Owner);
                if (!settings.UsePotions && !pile.Cards.Any(c => c.CanPlay())) break;

                CardModel? card = null;
                PotionModel? potion = null;
                Creature? target = null;
                bool endTurn = false;
                if (searchWorks)
                {
                    try
                    {
                        (card, potion, target, endTurn) = await Choose(player, settings, thinking);
                        if (settings.Mode == "observe")
                        {
                            MainFile.Logger.Info($"[observe] search would play {card?.Id.Entry ?? potion?.Id.Entry ?? "end turn"}");
                            card = null; potion = null; endTurn = false;
                        }
                    }
                    catch (Exception e)
                    {
                        MainFile.Logger.Warn($"search failed, vanilla plays this card: {e.Message}");
                        LastFight.Event($"search failed, vanilla played the card: {e.Message}");
                        if (e is InvalidOperationException) searchWorks = false;
                    }
                }
                if (endTurn) break;
                if (CombatManager.Instance.IsOverOrEnding) break;     // the search took time: the fight may have moved on
                if (potion != null)
                {
                    await potion.OnUseWrapper(choiceContext, target);
                    continue;
                }
                if (card == null)
                {
                    card = pile.Cards.FirstOrDefault(c => c.CanPlay());
                    if (card == null) break;
                    target = VanillaTarget(earring, card, combatState);
                }
                await card.SpendResources();
                await CardCmd.AutoPlay(choiceContext, card, target, AutoPlayType.Default, skipXCapture: true);
                PlannedSelector.ClearPlan();
            }
            hitCap = cardsPlayed >= MaxCards;
        }
        await thinking.Done();
        DebugOverlay.Clear();
        if (cardsPlayed > 0)
        {
            var line = hitCap ? new LocString("relics", "WHISPERING_EARRING.warning") : new LocString("relics", "WHISPERING_EARRING.approval");
            TalkCmd.Play(line, earring.Owner.Creature, VfxColor.Purple);
        }
        if (settings.EveryTurn && settings.Mode == "play" && !CombatManager.Instance.IsOverOrEnding
            && earring.Owner.PlayerCombatState.TurnNumber == startTurnAtEntry)
        {
            MainFile.Logger.Info("every turn: ending the turn");
            PlayerCmd.EndTurn(player, canBackOut: false);
        }
    }

    /// <summary>Asks the sidecar for the next card. A null card with endTurn false means "no usable answer".</summary>
    private static async Task<(CardModel?, PotionModel?, Creature?, bool)> Choose(Player player, ModSettings settings, Thinking thinking)
    {
        var state = CombatSnapshot.Build(player);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var searching = SidecarClient.Search(state, settings);
        _ = DebugOverlay.Follow(searching, player);
        var reply = await thinking.Wait(searching);
        long ms = clock.ElapsedMilliseconds;
        LastFight.Record(state, reply.Raw);
        foreach (var warning in reply.Warnings) MainFile.Logger.Warn($"[sidecar] {warning}");

        PlannedSelector.SetPlan(reply.Stats, state, reply.Action);
        string kind = reply.Action.GetProperty("action").GetString() ?? "";
        var handNow = PileType.Hand.GetPile(player).Cards.Select(c => c.Id.Entry);
        int sims = reply.Stats.ValueKind == JsonValueKind.Object && reply.Stats.TryGetProperty("num_sims", out var ns) && ns.ValueKind == JsonValueKind.Number ? ns.GetInt32() : -1;
        MainFile.Logger.Info($"search ({ms} ms, {sims} sims): {reply.Action} hand=[{string.Join(", ", handNow)}] energy={player.PlayerCombatState.Energy} {Summary(reply.Stats)}");
        string note = ReplacedBy(reply.Stats);
        if (kind == "end_turn") { DebugOverlay.Final(null, true, note); return (null, null, null, true); }
        if (kind == "use_potion") return UsePotion(player, reply.Action);
        if (kind != "play_card") throw new InvalidDataException($"search answered {kind}; only cards and potions are used here");

        int index = reply.Action.GetProperty("card_index").GetInt32();
        var hand = PileType.Hand.GetPile(player).Cards;
        if (index < 0 || index >= hand.Count) throw new InvalidDataException($"card_index {index} is not in the hand");
        var card = hand[index];
        DebugOverlay.Final(card, false, note);
        if (!card.CanPlay()) throw new InvalidDataException($"{card.Id.Entry} cannot be played now");

        Creature? target = null;
        if (card.TargetType == TargetType.AnyEnemy)
        {
            var enemies = CombatSnapshot.LivingEnemies(player);
            int t = reply.Action.TryGetProperty("target", out var tj) && tj.ValueKind == JsonValueKind.Number ? tj.GetInt32() : -1;
            if (t < 0 || t >= enemies.Count) throw new InvalidDataException($"target {t} is not a living enemy");
            target = enemies[t];
        }
        else if (card.TargetType == TargetType.AnyPlayer)
            target = player.Creature;
        else if (card.TargetType == TargetType.AnyAlly)
            target = VanillaTarget(null, card, player.Creature.CombatState!, player);
        return (card, null, target, false);
    }

    private static (CardModel?, PotionModel?, Creature?, bool) UsePotion(Player player, JsonElement action)
    {
        int slot = action.GetProperty("slot").GetInt32();
        if (slot < 0 || slot >= player.PotionSlots.Count) throw new InvalidDataException($"potion slot {slot} does not exist");
        var potion = player.GetPotionAtSlotIndex(slot) ?? throw new InvalidDataException($"no potion in slot {slot}");
        if (potion.IsQueued || !potion.PassesCustomUsabilityCheck) throw new InvalidDataException($"{potion.Id.Entry} cannot be used now");

        Creature? target = null;
        if (potion.TargetType == TargetType.AnyEnemy)
        {
            var enemies = CombatSnapshot.LivingEnemies(player);
            int t = action.TryGetProperty("target", out var tj) && tj.ValueKind == JsonValueKind.Number ? tj.GetInt32() : -1;
            if (t < 0 || t >= enemies.Count) throw new InvalidDataException($"target {t} is not a living enemy");
            target = enemies[t];
        }
        else if (potion.TargetType is TargetType.Self or TargetType.AnyPlayer or TargetType.AnyAlly)
            target = player.Creature;
        return (null, potion, target, false);
    }

    /// <summary>"Thinking..." above the Earring's owner once the searches of this turn have taken more than a second; gone when the Earring is done.</summary>
    private sealed class Thinking
    {
        private const double AfterSeconds = 1.0;
        private readonly Creature _speaker;
        private readonly bool _enabled;
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private NSpeechBubbleVfx? _bubble;

        public Thinking(Creature speaker, bool enabled) { _speaker = speaker; _enabled = enabled; }

        public async Task<T> Wait<T>(Task<T> search)
        {
            _clock.Start();
            try
            {
                if (_enabled && _bubble == null)
                {
                    var wait = TimeSpan.FromSeconds(Math.Max(0.0, AfterSeconds - _spent));
                    if (await Task.WhenAny(search, Task.Delay(wait)) != search && !_speaker.IsDead)
                        _bubble = TalkCmd.Play(new LocString("relics", "VAKKU_PHD.thinking"), _speaker, VfxColor.Purple, VfxDuration.Forever);
                }
                return await search;
            }
            finally
            {
                _clock.Stop();
                _spent += _clock.Elapsed.TotalSeconds;
                _clock.Reset();
            }
        }

        private double _spent;

        public async Task Done()
        {
            var bubble = _bubble;
            _bubble = null;
            if (bubble != null && Godot.GodotObject.IsInstanceValid(bubble))
                await bubble.AnimOut();
        }
    }

    /// <summary>"(paired)" or "(order)" when a check after the tree search changed the answer.</summary>
    private static string ReplacedBy(JsonElement stats)
    {
        if (stats.ValueKind != JsonValueKind.Object) return "";
        bool Replaced(string name) => stats.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object && v.TryGetProperty("replaced", out var r) && r.ValueKind == JsonValueKind.True;
        return Replaced("order") ? "(order check)" : Replaced("paired") ? "(paired check)" : "";
    }

    private static string Summary(JsonElement stats)
    {
        if (stats.ValueKind != JsonValueKind.Object) return "";
        string Get(string n) => stats.TryGetProperty(n, out var v) ? v.ToString() : "-";
        bool paired = stats.TryGetProperty("paired", out var p) && p.ValueKind == JsonValueKind.Object;
        bool order = stats.TryGetProperty("order", out var o) && o.ValueKind == JsonValueKind.Object;
        return $"exit={Get("exit_reason")} paired={(paired ? "yes" : "no")} order={(order ? "yes" : "no")} {ReplacedBy(stats)}";
    }

    private static Creature? VanillaTarget(WhisperingEarring? earring, CardModel card, ICombatState combat, Player? owner = null)
    {
        var self = earring?.Owner ?? owner!;
        return card.TargetType switch
        {
            TargetType.AnyEnemy => combat.HittableEnemies.FirstOrDefault(),
            TargetType.AnyAlly => self.RunState.Rng.CombatTargets.NextItem(combat.Allies.Where(c => c != null && c.IsAlive && c.IsPlayer && c != self.Creature)),
            TargetType.AnyPlayer => self.Creature,
            _ => null,
        };
    }
}

/// <summary>"Give extra energy" off removes the relic's +1.</summary>
[HarmonyPatch(typeof(WhisperingEarring), nameof(WhisperingEarring.ModifyMaxEnergy))]
public static class EarringEnergyPatch
{
    public static void Postfix(WhisperingEarring __instance, Player player, decimal amount, ref decimal __result)
    {
        if (player == __instance.Owner && !ModSettings.Current.ExtraEnergy)
            __result = amount;
    }
}
