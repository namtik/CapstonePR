using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Serialization;
using Battle.Card;
using Battle.Deck;
using Battle.Relic;
using Battle.UI;
using Sashindo.VFX;

namespace Battle
{
    public partial class NewBattleController
    {
        // 현재 적의 허용 방해행동 마스크(길이 6). EnemyData.disruptionActions 기준, 비면 null(전체 허용).
        bool[] CurrentEnemyDisruptionMask() => EnemyDisruptionMaskOf(_enemyStat);

        bool[] EnemyDisruptionMaskOf(EnemyStat stat)
        {
            var data = stat != null ? stat.Data : null;
            if (data == null || data.disruptionActions == null || data.disruptionActions.Length == 0)
                return null;
            return data.BuildDisruptionMask();
        }

        // 몬스터별 직전 방해행동(-1=없음)
        int LastDisruptionOf(EnemyController e) =>
            e != null && _lastDisruptionBy.TryGetValue(e, out int a) ? a : -1;

        // 몬스터별 회복 쿨다운(0=사용 가능)
        int RecoverCooldownOf(EnemyController e) =>
            e != null && _recoverCooldownBy.TryGetValue(e, out int c) ? c : 0;

        // 직전 방해행동을 제외한 허용 마스크(길이 6). 연속 발동을 막되, 제외 후 남는 행동이 없으면 제외하지 않는다.
        // 직전 행동은 '이 몬스터'의 기록만 본다 — 동료가 쓴 행동은 막지 않는다.
        bool[] DisruptionAllowedExcludingLast(EnemyController source)
        {
            bool[] baseMask = EnemyDisruptionMaskOf(source != null ? source.GetComponent<EnemyStat>() : _enemyStat); // null = 6종 전체 허용
            bool[] mask = new bool[6];
            int allowedCount = 0;
            for (int i = 0; i < 6; i++)
            {
                mask[i] = baseMask == null || (i < baseMask.Length && baseMask[i]);
                if (mask[i]) allowedCount++;
            }
            int last = LastDisruptionOf(source);
            // 직전 행동 제외 — 단, 남는 행동이 하나라도 있을 때만(전부 막히는 것 방지)
            if (last >= 0 && last < 6 && mask[last] && allowedCount > 1)
                mask[last] = false;
            return mask;
        }

        // AI 미사용/폴백 — 가용 행동 중 무작위 1개 선택(몬스터 허용 방해행동으로 제한)
        int RandomFallbackPick(bool recoverReady, bool[] allowed)
        {
            bool Ok(int a) => allowed == null || (a < allowed.Length && allowed[a]);

            var pool = new List<int>();
            if (Ok(0)) pool.Add(0);
            if (Ok(1)) pool.Add(1);
            if (Ok(2)) pool.Add(2);
            if (Ok(3)) pool.Add(3);
            if (recoverReady && Ok(4)) pool.Add(4);
            if (_deck.HandCount >= 2 && Ok(5)) pool.Add(5);
            if (pool.Count == 0) pool.Add(1); // 전부 막히면 탈진 폴백
            return pool[Random.Range(0, pool.Count)];
        }

        void LogEnemyDisruption(int action)
        {
            Sprite portrait = _enemyStat != null && _enemyStat.Data != null ? _enemyStat.Data.enemySprite : null;
            string enemyName = _enemyStat != null && _enemyStat.Data != null ? _enemyStat.Data.enemyName : null;
            BattleLog.RecordDisruption(action, portrait, EnemyCombatParty.AliveIndexOf(_enemy), enemyName);
        }

        static string EnemyNameOf(EnemyController e)
        {
            var st = e != null ? e.GetComponent<EnemyStat>() : null;
            return st != null && st.Data != null ? st.Data.enemyName : (e != null ? e.name : "?");
        }

        // 동료가 깐 효과가 아직 살아 있는지
        bool PartyEffectAlive(PartyEffect fx)
        {
            int age = _cardsPlayedThisBattle - fx.cardsAt;
            switch (fx.action)
            {
                case 0: // 저주 — 그 속성 저주가 아직 걸려 있음
                    for (int i = 0; i < _curses.Count; i++)
                        if (_curses[i].element == fx.curseElement && _curses[i].Active) return true;
                    return false;
                case 1: return !fx.exhaustDrawn && age < EXHAUST_LINGER_CARDS; // 탈진 카드가 아직 덱에 있음
                case 2: return age < ABSORB_LINGER_CARDS;                     // 흡수 직후 몇 장
                case 3: return fx.enhanceTarget != null && fx.enhanceTarget.IsAlive && fx.enhanceTarget.IsNextAttackBuffed; // 강화 공격 대기 중
                case 4: return age < RECOVER_LINGER_CARDS;
                default: return age < DISCARD_LINGER_CARDS;
            }
        }

        // 죽은 효과 정리
        void PrunePartyEffects()
        {
            for (int i = _partyEffects.Count - 1; i >= 0; i--)
                if (!PartyEffectAlive(_partyEffects[i])) _partyEffects.RemoveAt(i);
        }

        // 선택 보너스[6] — 다른 몬스터가 깔아 둔 살아 있는 효과마다 S(a, 그 효과)를 더한다. 동료 효과가 없으면 null.
        // bestPartner: 행동별로 가장 큰 양의 시너지를 이루는 효과 이름(연출·로그용)
        float[] PartySynergyBias(EnemyController self, out string[] bestPartner)
        {
            bestPartner = null;
            if (!usePartyCoordination) return null;
            PrunePartyEffects();
            float[] bias = null;
            var bestVal = new float[6];
            for (int i = 0; i < _partyEffects.Count; i++)
            {
                var fx = _partyEffects[i];
                if (fx.source == self) continue; // 자기 효과는 보지 않음(1마리 전투 불변)
                if (bias == null) { bias = new float[6]; bestPartner = new string[6]; }
                for (int a = 0; a < 6; a++)
                {
                    float s = Battle.AI.PartyCoordinator.PairScore(a, fx.action);
                    bias[a] += s;
                    if (s > bestVal[a]) { bestVal[a] = s; bestPartner[a] = Battle.AI.PartyCoordinator.SynergyName(a, fx.action); }
                }
            }
            return bias;
        }

        void RecordPartyEffect(PartyEffect fx)
        {
            if (fx.source == null) return;
            fx.cardsAt = _cardsPlayedThisBattle;
            _partyEffects.Add(fx);
        }

        // 파티 조율용 사전 평가 — 바인딩 없이 이 몬스터 기준의 Q·가용 마스크만 계산(탐험·디버그 게시 없음)
        Battle.AI.AiDecision EvaluateMember(EnemyController e)
        {
            EnemyStat st = e.GetComponent<EnemyStat>();
            bool recoverReady = RecoverCooldownOf(e) <= 0;
            bool[] allowed = DisruptionAllowedExcludingLast(e);
            bool enhanceActive = Battle.AI.EnemyDisruptionAI.PickEnhanceTarget(e) == null;
            float[] team = Battle.AI.EnemyDisruptionAI.BuildTeamContext(e);
            float[] bias = PartySynergyBias(e, out _);
            return Battle.AI.EnemyDisruptionAI.Decide(_deck, st, _player, recoverReady, 0f, onlineLearning,
                                                      _curses.Count > 0, enhanceActive, _elementInputCount, allowed, team, publish: false,
                                                      selectBias: bias);
        }

        // 지금 행동하는 적 + 대기열에 함께 오른 다른 적들의 방해행동을 한 번에 배정한다.
        // 1마리뿐이면 계획을 만들지 않는다(개별 판단 그대로).
        void PlanPartyDisruptions(EnemyController first)
        {
            var members = new List<EnemyController> { first };
            foreach (var a in _attackQueue)
            {
                if (!a.disruption || a.enemy == null || !a.enemy.IsAlive) continue;
                if (members.Contains(a.enemy) || _partyPlan.ContainsKey(a.enemy)) continue;
                if (members.Count >= Battle.AI.PartyCoordinator.MAX_MEMBERS) break;
                members.Add(a.enemy);
            }
            if (members.Count < 2) return;

            var qs = new List<float[]>();
            var masks = new List<bool[]>();
            for (int i = 0; i < members.Count; i++)
            {
                var d = EvaluateMember(members[i]);
                var q = (float[])d.q.Clone();
                if (d.bias != null) for (int a = 0; a < q.Length && a < d.bias.Length; a++) q[a] += d.bias[a];
                qs.Add(q); // 이미 깔린 동료 효과와의 시너지도 조합 점수에 포함
                masks.Add(d.mask);
            }
            var plan = Battle.AI.PartyCoordinator.Plan(qs, masks);

            var parts = new List<string>();
            var partsKo = new List<string>(); // 디버그 창 표시용(한글 행동 이름)
            string[] koNames = { "저주", "탈진", "흡수", "강화", "회복", "버리기" };
            for (int i = 0; i < members.Count; i++)
            {
                int act = plan.actions[i];
                if (act < 0) continue;
                // 이 멤버와 시너지를 이루는 상대가 있으면 그 이름을 연출용으로 기록
                string syn = null;
                for (int j = 0; j < members.Count && syn == null; j++)
                    if (j != i && plan.actions[j] >= 0) syn = Battle.AI.PartyCoordinator.SynergyName(act, plan.actions[j]);
                _partyPlan[members[i]] = new PartyPlanEntry { action = act, synergyName = syn };
                parts.Add($"{EnemyNameOf(members[i])}={Battle.AI.EnemyAiModel.ActionNames[act]}");
                partsKo.Add($"{EnemyNameOf(members[i])}={koNames[act]}");
            }
            Battle.AI.AiDebug.PublishParty($"조율 {members.Count}마리 · 점수 {plan.score:F2} · 시너지 {plan.synergy:+0.00;-0.00}", string.Join(", ", partsKo));
            if (logVerbose)
                Log($"[파티AI] 조율 {members.Count}마리: {string.Join(", ", parts)} (점수 {plan.score:F2}, 시너지 {plan.synergy:+0.00;-0.00})");
        }

        // 적 방해행동 발동 — AI(또는 랜덤)로 1개 선택 후 분기 실행, 보상 추적 시작
        public string TriggerDisruption() => TriggerDisruption(_enemy);

        public string TriggerDisruption(EnemyController source)
        {
            // BindEnemy가 CurrentTarget(플레이어 조준 대상)을 덮어쓰므로, 파티 입력은 바인딩 전 조준 대상으로 계산한다
            EnemyController aimedBefore = EnemyCombatParty.CurrentTarget;
            if (source != null) BindEnemy(source);
            source = _enemy;
            // 방해행동도 적의 '행동' — 연출 동안 행동 순서 바 맨 위에 올리고 입력을 잠근다(공격 처리 중이면 공격자 유지)
            if (!_attackResolving)
            {
                _actingEnemy = source;
                _actingIsDisruption = true;
            }
            _enemyActionLockUntil = Mathf.Max(_enemyActionLockUntil, Time.time + disruptionLockSeconds);
            bool recoverReady = RecoverCooldownOf(source) <= 0;
            // 직전 방해행동(이 몬스터 기준)을 제외해 연속 발동을 막는다(AI·랜덤 폴백 공통 마스크)
            bool[] allowedMask = DisruptionAllowedExcludingLast(source);

            // 팀 대상 — 회복은 가장 약한 아군, 강화는 다음 공격이 가장 빠른 미강화 아군(둘 다 자신 포함)
            EnemyController enhanceTarget = Battle.AI.EnemyDisruptionAI.PickEnhanceTarget(source);
            EnemyController recoverTarget = Battle.AI.EnemyDisruptionAI.PickRecoverTarget(source);

            int pick;
            Battle.AI.AiDecision? rewardDecision = null;
            bool coordinated = false;        // 파티 조율 배정을 따랐는지
            string coordinatedSynergy = null; // 따랐다면 이루는 시너지 이름(없으면 null)
            string[] lingerPartner = null;    // 행동별로 살아 있는 동료 효과와 이루는 시너지 이름
            if (useAiDisruption && Battle.AI.EnemyAiModel.Loaded)
            {
                try
                {
                    // self-state(상태의존 마스크용): 이미 건 저주, 강화 걸 대상 유무, 현재 각성 게이지
                    bool curseActive = _curses.Count > 0;
                    bool enhanceActive = enhanceTarget == null; // 파티 전원이 이미 강화됨
                    EnemyCombatParty.CurrentTarget = aimedBefore;
                    float[] team = Battle.AI.EnemyDisruptionAI.BuildTeamContext(source);
                    EnemyCombatParty.CurrentTarget = _enemy;
                    // 파티 조율: 함께 대기 중인 동료가 있으면 조합을 먼저 정한다(이 몬스터가 묶음의 첫 행동자일 때 1회)
                    if (usePartyCoordination && EnemyCombatParty.IsMulti && source != null && !_partyPlan.ContainsKey(source))
                    {
                        EnemyCombatParty.CurrentTarget = aimedBefore;
                        PlanPartyDisruptions(source);
                        EnemyCombatParty.CurrentTarget = _enemy;
                    }
                    // 동료가 깔아 둔 효과(강화 대기·저주·탈진 카드 등)와의 시너지 — 동시 발동이 아니어도 연계한다
                    float[] synergyBias = PartySynergyBias(source, out lingerPartner);
                    var decision = Battle.AI.EnemyDisruptionAI.Decide(_deck, _enemyStat, _player, recoverReady, aiExplorationEpsilon, onlineLearning,
                                                                      curseActive, enhanceActive, _elementInputCount, allowedMask, team,
                                                                      selectBias: synergyBias);
                    // 배정된 행동이 지금도 가능하면 따른다(앞선 동료 행동으로 상황이 바뀌어 막혔으면 개별 판단 유지).
                    // 탐험 선택은 그대로 둬 학습 다양성을 지킨다. Q 학습은 실제로 한 행동 기준이라 덮어써도 유효하다.
                    if (source != null && _partyPlan.TryGetValue(source, out PartyPlanEntry planned))
                    {
                        _partyPlan.Remove(source);
                        if (!decision.explored && planned.action >= 0 && planned.action < decision.mask.Length && decision.mask[planned.action])
                        {
                            decision.action = planned.action;
                            coordinatedSynergy = planned.synergyName;
                            coordinated = true;
                        }
                    }
                    pick = decision.action;
                    // 계획 시너지가 없으면, 살아 있는 동료 효과와 이루는 연계를 연출에 쓴다
                    if (coordinatedSynergy == null && lingerPartner != null && pick >= 0 && pick < lingerPartner.Length)
                        coordinatedSynergy = lingerPartner[pick];
                    if (logVerbose)
                        Log($"[적AI] {EnemyNameOf(source)} μ=[{string.Join(",", System.Array.ConvertAll(decision.membership, v => v.ToString("F2")))}]" +
                            (EnemyCombatParty.IsMulti ? $" 파티=[{string.Join(",", System.Array.ConvertAll(team, v => v.ToString("F2")))}]" : "") +
                            $" -> 선택={Battle.AI.EnemyAiModel.ActionNames[pick]}{(decision.explored ? " (탐험)" : "")}{(coordinated ? " (조율)" : "")}" +
                            (coordinatedSynergy != null ? $" 연계={coordinatedSynergy}" : ""));
                    if (logAiDecisions) decision.logId = Battle.AI.DisruptionLogger.Log(decision, EnemyNameOf(source), coordinated);
                    rewardDecision = decision;
                    if (aiRewardGamma > 0f) TdOnDecision(decision, source);
                }
                catch (System.Exception e)
                {
                    Debug.LogWarning($"[적AI] 추론 실패 -> 랜덤 폴백: {e.Message}");
                    pick = RandomFallbackPick(recoverReady, allowedMask);
                }
            }
            else
            {
                pick = RandomFallbackPick(recoverReady, allowedMask);
            }

            // [테스트] StageTestPanel이 지정한 방해행동으로 교체(AI 학습 보상에는 반영하지 않음)
            if (_debugForcedDisruption.HasValue)
            {
                pick = Mathf.Clamp(_debugForcedDisruption.Value, 0, 5);
                _debugForcedDisruption = null;
                rewardDecision = null;
                Log($"[테스트] 방해행동 강제 -> {pick}");
            }

            // 다음 방해행동이 이번 것과 연속되지 않도록 이 몬스터의 직전 행동으로 기록
            if (source != null) _lastDisruptionBy[source] = pick;

            // 방해행동 종류에 맞는 몬스터 동작 애니메이션(3 강화·4 회복=버프 / 0 저주·1 탈진·2 흡수=디버프)
            _enemy?.PlayDisruptionMotion(pick == 3 || pick == 4);

            // 회복 쿨다운 진행 — 회복이 아닌 행동이 발동되면 이 몬스터의 쿨다운 1 감소
            if (pick != 4 && source != null && RecoverCooldownOf(source) > 0)
                _recoverCooldownBy[source] = RecoverCooldownOf(source) - 1;

            LogEnemyDisruption(pick);

            string msg = RunDisruption(pick, source, rewardDecision, enhanceTarget, recoverTarget);
            BeginComboIfLinked(pick, source); // 동료 효과와 시너지 쌍이면 협공 성과 추적(팀 보상)
            if (coordinatedSynergy != null) msg = $"협공({coordinatedSynergy}) — {msg}";
            return msg;
        }

        // 방해행동 실제 실행(분기별 효과·보상 추적). 반환: 몬스터 머리 위 알림 문구
        string RunDisruption(int pick, EnemyController source, Battle.AI.AiDecision? rewardDecision,
                             EnemyController enhanceTarget, EnemyController recoverTarget)
        {
            switch (pick)
            {
                case 0: // 저주 — 한 속성 카드 사용 시 플레이어 피해(2회 지속). 손패에 가장 많은 속성을 노린다.
                {
                    CardElement target = Battle.AI.EnemyDisruptionAI.PickCurseElement(_deck);
                    string curseSource = _enemyStat != null && _enemyStat.Data != null ? _enemyStat.Data.enemyName : null;
                    ApplyElementCurse(target, CURSE_DURATION_USES, curseSource);
                    RecordPartyEffect(new PartyEffect { action = 0, source = source, curseElement = target });
                    SfxManager.Instance?.PlayCurse();
                    if (rewardDecision.HasValue) BeginTrack(rewardDecision.Value, 0, source).curseElement = target;
                    Log($"[방해] {target} 속성 저주 — 카드 사용 {CURSE_DURATION_USES}회 동안 지속");
                    return $"방해: {ElementName(target)} 부적 저주!";
                }
                case 1: // 탈진 — 소멸 무속성 더미 카드(500)를 버린 카드 더미에 넣음
                {
                    var dummy = CardDatabase.CreateNeutralFillerInstance();
                    if (dummy != null) _deck.AddToDiscard(dummy);
                    RecordPartyEffect(new PartyEffect { action = 1, source = source, exhaustCard = dummy });
                    handHud?.Refresh();
                    SfxManager.Instance?.PlayExhaust();
                    if (rewardDecision.HasValue) BeginTrack(rewardDecision.Value, 1, source).exhaustCard = dummy;
                    Log("[방해] 탈진 — 소멸 무속성 카드 1장 버린 더미에 삽입");
                    return "방해: 탈진 부적 삽입!";
                }
                case 2: // 흡수 — 각성 게이지를 ABSORB_AMOUNT만큼 감소  [즉시형]
                {
                    int absorb = ABSORB_AMOUNT;
                    int before = _elementInputCount;
                    _elementInputCount = Mathf.Max(0, _elementInputCount - absorb);
                    RecordPartyEffect(new PartyEffect { action = 2, source = source });
                    UpdateAwakenText();
                    SfxManager.Instance?.PlayAbsorb();
                    if (rewardDecision.HasValue) ObserveDisruption(rewardDecision.Value, 2, AbsorbReward(before));
                    Log($"[방해] 흡수 — 각성 게이지 -{absorb} ({before} -> {_elementInputCount})");
                    return "방해: 각성 게이지 흡수!";
                }
                case 3: // 강화 — 다음 공격이 가장 빠른 아군(자신 포함)의 다음 공격 1회 증가(+50%)
                {
                    EnemyController buffed = enhanceTarget != null ? enhanceTarget : _enemy;
                    buffed?.BuffNextAttack();
                    RecordPartyEffect(new PartyEffect { action = 3, source = source, enhanceTarget = buffed });
                    SfxManager.Instance?.PlayEnhance();
                    if (rewardDecision.HasValue)
                    {
                        var t = BeginTrack(rewardDecision.Value, 3, source);
                        t.enhanceTarget = buffed;
                        t.playerHpAtFire = _player != null ? _player.currentHp : 0;
                    }
                    if (buffed != null && buffed != _enemy)
                    {
                        Log($"[방해] 강화 — 동료 {EnemyNameOf(buffed)}의 다음 공격 피해 증가(1회)");
                        return $"방해: {EnemyNameOf(buffed)} 강화!";
                    }
                    Log("[방해] 강화 — 적 다음 공격 피해 증가(1회)");
                    return "방해: 강화!";
                }
                case 4: // 회복 — 가장 약한 아군(자신 포함) HP 10% 회복, 재사용까지 이 몬스터의 다른 방해행동 2회 필요  [즉시형]
                {
                    if (source != null) _recoverCooldownBy[source] = 2;
                    RecordPartyEffect(new PartyEffect { action = 4, source = source, healTarget = recoverTarget != null ? recoverTarget : _enemy });
                    EnemyController healed = recoverTarget != null ? recoverTarget : _enemy;
                    EnemyStat healStat = healed != null ? healed.GetComponent<EnemyStat>() : _enemyStat;
                    float hpBefore = healStat != null ? healStat.currentHp : 0f;
                    if (healStat != null)
                    {
                        float heal = healStat.maxHp * RECOVER_RATIO;
                        healStat.Heal(heal);
                        string who = healed != _enemy ? $"동료 {EnemyNameOf(healed)}" : "적";
                        Log($"[방해] 회복 — {who} HP +{heal:F0} (최대 {RECOVER_RATIO * 100f:F0}%)");
                    }
                    SfxManager.Instance?.PlayHeal();
                    if (rewardDecision.HasValue) ObserveDisruption(rewardDecision.Value, 4, RecoverReward(healStat, hpBefore));
                    return healed != null && healed != _enemy ? $"방해: {EnemyNameOf(healed)} 회복!" : "방해: 회복!";
                }
                default: // 5 버리기 — 패에서 무작위 1장 버림(가라카사오바케는 2장)  [즉시형]
                {
                    int handBefore = _deck != null ? _deck.HandCount : 0;
                    int discardCount = DISCARD_DISRUPTION_COUNT;
                    // 특이사항(가라카사오바케): 버리기 방해 발동 시 무작위로 부적 2장을 버리게 한다
                    if (_enemy != null && _enemy.Ability == EnemySpecialAbility.DisruptionDiscardRandom)
                        discardCount = DISRUPTION_DISCARD_RANDOM_ABILITY_COUNT;
                    int n = Mathf.Min(discardCount, _deck != null ? _deck.HandCount : 0);
                    if (n > 0) DiscardRandomFromHand(n);
                    RecordPartyEffect(new PartyEffect { action = 5, source = source });
                    SfxManager.Instance?.PlayDiscard();
                    if (rewardDecision.HasValue) ObserveDisruption(rewardDecision.Value, 5, DiscardReward(handBefore));
                    Log($"[방해] 버리기 — 패에서 무작위 {n}장 버림");
                    return "방해: 부적 무작위 버리기!";
                }
            }
        }

        // 방해(버리기): 플레이어가 패에서 count장을 직접 선택해 버림.
        // 선택 대기열로 넣어, 카드 효과 선택창과 겹쳐도 콜백이 덮어써지지 않고 차례대로 열린다.
        void EnqueueEnemyForcedDiscard(int count)
        {
            if (handHud == null) return;
            // 빈 칸 count개를 한 번에 채워 확정(패가 count장보다 적으면 그 수만큼)
            EnqueueHandMultiSelection($"버릴 카드를 선택하세요 ({count}장)", count, cards =>
            {
                if (cards == null) return;
                foreach (var card in cards)
                    if (card != null) _deck.DiscardCardFromHand(card);
                RefillAwakenHand();
            }, null);

        }

        // 지연형(저주/탈진/강화) 추적 시작 — 몬스터당 1개. 같은 몬스터의 직전 미발현 추적만 먼저 마감한다
        // (동료의 추적은 건드리지 않으므로 다수 전투에서도 행동마다 보상이 따로 들어간다).
        DisruptionTrack BeginTrack(Battle.AI.AiDecision decision, int action, EnemyController source)
        {
            for (int i = _tracks.Count - 1; i >= 0; i--)
                if (i < _tracks.Count && _tracks[i].source == source) ResolveTrackUnfired(_tracks[i]);
            var t = new DisruptionTrack { decision = decision, action = action, source = source, cardsAt = _cardsPlayedThisBattle };
            _tracks.Add(t);
            return t;
        }

        // 즉시형(흡수/회복/버리기): 발동 시점 가치로 보상 확정 후 학습/게시
        void ObserveDisruption(Battle.AI.AiDecision decision, int action, float reward)
        {
            reward = Mathf.Clamp(reward, -1f, 1f);
            if (aiRewardGamma > 0f) { TdSetReward(decision, reward, immediate: true); return; }
            Battle.AI.DisruptionLogger.LogReward(decision.logId, action, reward, true, -1, false);
            if (onlineLearning) Battle.AI.OnlineQLearner.Observe(decision.membership, decision.context, decision.team, action, reward);
            float drift = Battle.AI.OnlineQLearner.WeightDriftFromBase();
            Battle.AI.AiDebug.PublishReward(action, reward, true, drift);
            if (logVerbose)
                Log($"[적AI{(onlineLearning ? "학습" : "관찰")}] {Battle.AI.EnemyAiModel.ActionNames[action]} r={reward:+0.00;-0.00} (즉시) drift={drift:F3}");
        }

        // 지연형 발현 -> 보상 확정 후 학습/게시
        void ResolveTrack(DisruptionTrack t, float reward)
        {
            if (t == null || !_tracks.Remove(t)) return;
            reward = Mathf.Clamp(reward, -1f, 1f);
            if (aiRewardGamma > 0f) { TdSetReward(t.decision, reward, immediate: false); return; }
            Battle.AI.DisruptionLogger.LogReward(t.decision.logId, t.action, reward, false, -1, false);
            if (onlineLearning) Battle.AI.OnlineQLearner.Observe(t.decision.membership, t.decision.context, t.decision.team, t.action, reward);
            float drift = Battle.AI.OnlineQLearner.WeightDriftFromBase();
            Battle.AI.AiDebug.PublishReward(t.action, reward, false, drift);
            if (logVerbose)
                Log($"[적AI{(onlineLearning ? "학습" : "관찰")}] {EnemyNameOf(t.source)} {Battle.AI.EnemyAiModel.ActionNames[t.action]} r={reward:+0.00;-0.00} (발현) drift={drift:F3}");
        }

        // 새 방해결정: 같은 몬스터의 직전 전이들 s'를 채우고 완성분 학습 후 새 전이 적재
        // (몬스터마다 독립 에이전트 — 동료의 결정을 s'로 쓰지 않는다)
        void TdOnDecision(Battle.AI.AiDecision decision, EnemyController source)
        {
            for (int i = 0; i < _tdQueue.Count; i++)
                if (!_tdQueue[i].hasNext && _tdQueue[i].source == source)
                {
                    _tdQueue[i].nextMu = decision.membership;
                    _tdQueue[i].nextCtx = decision.context;
                    _tdQueue[i].nextTeam = decision.team;
                    _tdQueue[i].nextLogId = decision.logId;
                    _tdQueue[i].hasNext = true;
                }
            TdFlush();
            _tdQueue.Add(new TdTransition { mu = decision.membership, ctx = decision.context, team = decision.team, action = decision.action, source = source, logId = decision.logId });
        }

        // 같은 결정의 전이에 보상을 채움(완성되면 학습)
        void TdSetReward(Battle.AI.AiDecision decision, float reward, bool immediate)
        {
            for (int i = 0; i < _tdQueue.Count; i++)
                if (!_tdQueue[i].hasReward && ReferenceEquals(_tdQueue[i].mu, decision.membership))
                {
                    _tdQueue[i].reward = reward;
                    _tdQueue[i].hasReward = true;
                    _tdQueue[i].immediate = immediate;
                    break;
                }
            TdFlush();
        }

        // 보상과 s'가 모두 확정된 전이를 TD 학습 후 큐에서 제거.
        // 결정한 몬스터가 쓰러졌으면 s'가 오지 않으므로 터미널(s'=null)로 학습한다.
        void TdFlush()
        {
            for (int i = _tdQueue.Count - 1; i >= 0; i--)
            {
                var t = _tdQueue[i];
                bool sourceGone = t.source == null || !t.source.IsAlive;
                if (!t.hasReward || !(t.hasNext || sourceGone)) continue;
                if (onlineLearning)
                {
                    if (t.hasNext) Battle.AI.OnlineQLearner.ObserveTD(t.mu, t.ctx, t.team, t.action, t.reward, t.nextMu, t.nextCtx, t.nextTeam, aiRewardGamma);
                    else Battle.AI.OnlineQLearner.ObserveTD(t.mu, t.ctx, t.team, t.action, t.reward, null, null, null, aiRewardGamma);
                }
                Battle.AI.DisruptionLogger.LogReward(t.logId, t.action, t.reward, t.immediate, t.hasNext ? t.nextLogId : -1, !t.hasNext);
                float drift = Battle.AI.OnlineQLearner.WeightDriftFromBase();
                Battle.AI.AiDebug.PublishReward(t.action, t.reward, t.immediate, drift);
                if (logVerbose)
                    Log($"[적AI{(onlineLearning ? "학습" : "관찰")}] {EnemyNameOf(t.source)} {Battle.AI.EnemyAiModel.ActionNames[t.action]} r={t.reward:+0.00;-0.00} " +
                        $"(TD γ={aiRewardGamma:F2}{(t.immediate ? ", 즉시" : ", 발현")}{(t.hasNext ? "" : ", 터미널")}) drift={drift:F3}");
                _tdQueue.RemoveAt(i);
            }
        }

        // 전투 종료/리셋: 남은 전이를 터미널(s'=null)로 학습, 보상 미확정분은 버림
        void TdFlushTerminal()
        {
            for (int i = 0; i < _tdQueue.Count; i++)
            {
                var t = _tdQueue[i];
                if (!t.hasReward) continue;
                if (onlineLearning) Battle.AI.OnlineQLearner.ObserveTD(t.mu, t.ctx, t.team, t.action, t.reward, null, null, null, aiRewardGamma);
                Battle.AI.DisruptionLogger.LogReward(t.logId, t.action, t.reward, t.immediate, -1, true);
                float drift = Battle.AI.OnlineQLearner.WeightDriftFromBase();
                Battle.AI.AiDebug.PublishReward(t.action, t.reward, t.immediate, drift);
                if (logVerbose)
                    Log($"[적AI학습] {Battle.AI.EnemyAiModel.ActionNames[t.action]} r={t.reward:+0.00;-0.00} (TD 터미널) drift={drift:F3}");
            }
            _tdQueue.Clear();
        }

        // 발현 못 하고 끝난 지연형 추적 마감(저주는 자해/회피분, 그 외 미발현 음수)
        void ResolveTrackUnfired(DisruptionTrack t)
        {
            if (t == null) return;
            if (t.action == 0) ResolveTrack(t, CurseReward(t.curseHits));
            else ResolveTrack(t, UNFIRED_REWARD);
        }

        // 남은 추적 전부 마감(전투 종료)
        void ResolveAllTracksUnfired()
        {
            var pending = new List<DisruptionTrack>(_tracks);
            for (int i = 0; i < pending.Count; i++) ResolveTrackUnfired(pending[i]);
            _tracks.Clear();
        }

        // 지연형 추적 — 시작 후 카드 사용 수가 한도를 넘으면 미발현 마감.
        // 강화를 받은 몬스터가 공격 전에 쓰러지면 발현될 수 없으므로 바로 미발현 마감한다.
        void TickDisruptionTrack()
        {
            if (_tracks.Count == 0) return;
            var pending = new List<DisruptionTrack>(_tracks);
            for (int i = 0; i < pending.Count; i++)
            {
                var t = pending[i];
                bool enhanceLost = t.action == 3 && (t.enhanceTarget == null || !t.enhanceTarget.IsAlive);
                if (enhanceLost || _cardsPlayedThisBattle - t.cardsAt >= disruptionTrackTimeoutCards) ResolveTrackUnfired(t);
            }
        }

        // 흡수 보상: 발동 직전 각성 근접도(임박할수록 가치 증가)
        float AbsorbReward(int awakenBefore)
        {
            float prox = EffectiveAwakenInput > 0 ? Mathf.Clamp01(awakenBefore / (float)EffectiveAwakenInput) : 0f;
            return Mathf.Clamp(prox * 2f - 0.6f, -1f, 1f);
        }

        // 회복 보상: 발동 직전 회복 대상의 빈사도(빈사일수록 가치 증가, 만피는 음수)
        float RecoverReward(EnemyStat target, float hpBefore)
        {
            float ratio = (target != null && target.maxHp > 0f) ? Mathf.Clamp01(hpBefore / target.maxHp) : 1f;
            return Mathf.Clamp((1f - ratio) * 2f - 1f, -1f, 1f);
        }

        // 버리기 보상: 발동 직전 손패 압박(가득 찰수록 가치 증가, 한도 5 기준)
        float DiscardReward(int handBefore)
        {
            float pressure = Mathf.Clamp01(handBefore / 5f);
            return Mathf.Clamp(pressure * 2f - 0.8f, -1f, 1f);
        }

        // 저주 보상: 자해 유도 시 강한+, 회피(제약 성공)는 약한+ (HP 못 깎아도 실패 아님)
        float CurseReward(int hits)
        {
            if (hits <= 0) return 0.2f;
            return Mathf.Clamp(0.3f + hits * 0.45f, -1f, 1f);
        }

        // 강화 보상: 발현 자체 +0.4, 그 사이 받은 HP 피해만큼 가산
        float EnhanceReward(int playerHpAtFire)
        {
            float lost = (_player != null && _player.maxHp > 0)
                ? Mathf.Clamp01((playerHpAtFire - _player.currentHp) / (float)_player.maxHp) : 0f;
            return Mathf.Clamp(0.4f + lost * 3f, -1f, 1f);
        }
    }
}
