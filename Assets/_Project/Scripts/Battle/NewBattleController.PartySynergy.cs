using System.Collections.Generic;
using UnityEngine;
using Battle.Card;

namespace Battle
{
    // 파티 시너지 팀 보상 — 협공 조합(강화+버리기 등)이 실제로 성과를 냈는지 판정해 시너지 값 S를 학습한다.
    // 한 몬스터가 방해행동을 쓸 때 다른 몬스터의 살아 있는 효과와 시너지 쌍을 이루면 '협공 추적'을 시작하고,
    // 조합별 성과 조건이 판정되면 팀 보상 t(−1~1)로 PartyCoordinator의 S를 갱신한다.
    public partial class NewBattleController
    {
        const int COMBO_TIMEOUT_CARDS = 12;       // 협공 추적 최대 카드 사용 수(전투가 카드 사용으로 진행되므로 시간이 아닌 사용 수 기준)
        const float COMBO_TIMEOUT_REWARD = -0.3f; // 한도 안에 판정이 안 나면 약한 음수
        const int AWAKEN_DELAY_WINDOW_CARDS = 6;  // 흡수+탈진: 이 장수 동안 각성이 안 나오면 성공

        // 진행 중인 협공 한 건
        class ComboTrack
        {
            public int a, b;                       // 시너지 쌍(행동 인덱스)
            public string name;                    // "강화+버리기" 등
            public EnemyController enhanceTarget;  // 강화가 낀 조합: 강화된 몬스터(그 공격으로 판정)
            public EnemyController healTarget;     // 회복+강화: 회복받은 몬스터
            public CardElement curseElement;       // 저주+버리기: 저주 속성
            public int playerHpAtStart;            // 시작 시 플레이어 HP
            public int cardsAt;                    // 시작 시 카드 사용 수
        }
        private readonly List<ComboTrack> _combos = new List<ComboTrack>();

        static bool Has(int a, int b, int x, int y) => (a == x && b == y) || (a == y && b == x);

        // 방금 실행한 행동(pick)이 다른 몬스터의 살아 있는 효과와 시너지 쌍을 이루면 협공 추적 시작
        void BeginComboIfLinked(int pick, EnemyController source)
        {
            if (!usePartyCoordination || source == null) return;
            PrunePartyEffects();

            // 방금 기록된 내 효과(강화 대상·회복 대상·저주 속성을 얻기 위해)
            PartyEffect mine = null;
            for (int i = _partyEffects.Count - 1; i >= 0; i--)
                if (_partyEffects[i].source == source && _partyEffects[i].action == pick) { mine = _partyEffects[i]; break; }

            // 가장 시너지가 큰 동료 효과 하나와 묶는다
            PartyEffect partner = null;
            float best = 0f;
            for (int i = 0; i < _partyEffects.Count; i++)
            {
                var fx = _partyEffects[i];
                if (fx.source == source || !Battle.AI.PartyCoordinator.IsSynergyPair(pick, fx.action)) continue;
                float s = Battle.AI.PartyCoordinator.PairScore(pick, fx.action);
                if (partner == null || s > best) { partner = fx; best = s; }
            }
            if (partner == null) return;

            PartyEffect Of(int action) => mine != null && mine.action == action ? mine : (partner.action == action ? partner : null);
            var c = new ComboTrack
            {
                a = pick, b = partner.action,
                name = Battle.AI.PartyCoordinator.SynergyName(pick, partner.action),
                playerHpAtStart = _player != null ? _player.currentHp : 0,
                cardsAt = _cardsPlayedThisBattle,
            };
            var enh = Of(3); if (enh != null) c.enhanceTarget = enh.enhanceTarget;
            var rec = Of(4); if (rec != null) c.healTarget = rec.healTarget;
            var cur = Of(0); if (cur != null) c.curseElement = cur.curseElement;
            _combos.Add(c);
            if (logVerbose) Log($"[파티AI] 협공 추적 시작: {c.name}");
        }

        // 팀 보상 확정 → 시너지 값 학습
        void ResolveCombo(ComboTrack c, float t)
        {
            if (!_combos.Remove(c)) return;
            t = Mathf.Clamp(t, -1f, 1f);
            float before = Battle.AI.PartyCoordinator.PairScore(c.a, c.b);
            float after = onlineLearning ? Battle.AI.PartyCoordinator.ObserveTeamReward(c.a, c.b, t) : before;
            if (logAiDecisions) Battle.AI.DisruptionLogger.LogSynergy(c.a, c.b, t, before, after);
            Battle.AI.AiDebug.PublishSynergy($"{c.name}  t={t:+0.00;-0.00}  S {before:F2} -> {after:F2}{(onlineLearning ? "" : " (관찰)")}");
            if (logVerbose)
                Log($"[파티AI{(onlineLearning ? "학습" : "관찰")}] {c.name} 팀보상 t={t:+0.00;-0.00} S {before:F2} -> {after:F2}");
        }

        // 플레이어 HP 손실 비율(시작 대비)
        float ComboHpLostRatio(ComboTrack c) =>
            (_player != null && _player.maxHp > 0) ? Mathf.Clamp01((c.playerHpAtStart - _player.currentHp) / (float)_player.maxHp) : 0f;

        // 적 공격 발생 — 강화가 낀 조합(강화+버리기, 회복+강화)은 강화된 몬스터의 공격으로 판정
        void OnComboAttackFired(EnemyStat attacker)
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (c.enhanceTarget == null) continue;
                EnemyStat st = c.enhanceTarget.GetComponent<EnemyStat>();
                if (attacker != null && st != attacker) continue;
                float lost = ComboHpLostRatio(c);
                if (Has(c.a, c.b, 3, 5))
                    ResolveCombo(c, lost * 5f - 0.25f);              // 강화 공격이 최대 HP 5% 이상 깎아야 +
                else if (Has(c.a, c.b, 3, 4))
                {
                    bool healedAlive = c.healTarget != null && c.healTarget.IsAlive;
                    ResolveCombo(c, (healedAlive ? 0.3f : -0.5f) + lost * 3f); // 버틴 몬스터가 살아 있고 강공이 들어가면 +
                }
            }
        }

        // 저주 자해 발생 — 저주+버리기 성공
        void OnComboCurseHit(CardElement element)
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (Has(c.a, c.b, 0, 5) && c.curseElement == element) ResolveCombo(c, 0.8f);
            }
        }

        // 저주 종료 — 자해 없이 끝났으면 저주+버리기 실패
        void OnComboCurseEnded(CardElement element)
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (Has(c.a, c.b, 0, 5) && c.curseElement == element) ResolveCombo(c, -0.4f);
            }
        }

        // 각성 발동 — 흡수+탈진 창 안이면 실패(각성을 못 늦춤)
        void OnComboAwaken()
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (Has(c.a, c.b, 1, 2)) ResolveCombo(c, -0.6f);
            }
        }

        // 카드 사용 — 흡수+탈진 창을 각성 없이 넘기면 성공
        void OnComboCardPlayed()
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (Has(c.a, c.b, 1, 2) && _cardsPlayedThisBattle - c.cardsAt >= AWAKEN_DELAY_WINDOW_CARDS) ResolveCombo(c, 0.6f);
            }
        }

        // 매 프레임 점검 — 강화 대상이 죽었거나 카드 사용 수 한도를 넘으면 마감
        void TickCombos()
        {
            for (int i = _combos.Count - 1; i >= 0; i--)
            {
                if (i >= _combos.Count) continue;
                var c = _combos[i];
                if (c.enhanceTarget != null && !c.enhanceTarget.IsAlive) { ResolveCombo(c, -0.5f); continue; }
                if (_cardsPlayedThisBattle - c.cardsAt >= COMBO_TIMEOUT_CARDS) ResolveCombo(c, COMBO_TIMEOUT_REWARD);
            }
        }

        // 전투 종료 — 판정 못 한 협공은 학습 없이 버린다(전투가 끝나서 못 낸 성과를 실패로 보지 않음)
        void ClearCombos() => _combos.Clear();
    }
}
