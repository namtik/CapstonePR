using System.Collections.Generic;
using UnityEngine;
using Battle.Card;
using Battle.Deck;

namespace Battle.AI
{
    // 플레이어 카드 분류 범주
    public enum CardCategory { Burn, Fragment, Chain, Defense, Neutral }

    // 한 번의 방해행동 결정 결과(통합/로깅용)
    public struct AiDecision
    {
        public int action;          // 선택된 행동 인덱스 0..5
        public float[] features;    // 특성 [f1,f2,f3,f4,f5,f7]
        public float[] context;     // 컨텍스트 8차원
        public float[] team;        // 파티 컨텍스트 TEAM차원(1마리 전투는 전부 0)
        public float[] membership;  // 퍼지 소속도 μ[5]
        public float[] q;           // 행동가치 Q[6] (학습 대상, 보너스 제외)
        public float[] bias;        // 선택 보너스[6] — 동료가 깔아 둔 효과와의 시너지(선택에만 쓰고 학습하지 않음)
        public bool[] mask;         // 가용성 마스크 [6]
        public int handCount;       // 손패 수(원값)
        public bool recoverReady;   // 회복 쿨다운 준비 여부
        public bool explored;       // epsilon 탐험 선택 여부
        public int logId;           // DisruptionLogger 결정 ID(0 = 기록 안 함) — 보상 로그와 조인용
    }

    // FCM-RBFN 추론 — 현재 플레이어를 분석해 방해행동을 고른다
    public static class EnemyDisruptionAI
    {
        // 카드를 화상/파편/연쇄/방어/무속성으로 분류
        public static CardCategory Classify(CardData card)
        {
            if (card == null) return CardCategory.Neutral;
            if (card.IsFragment) return CardCategory.Fragment;
            if (card.IsNeutral) return CardCategory.Neutral;

            bool burn = false, chain = false, block = false, heal = false;
            int maxHits = 0;
            var effects = CardDatabase.GetEffects(card.id);
            if (effects != null)
            {
                for (int i = 0; i < effects.Count; i++)
                {
                    var e = effects[i];
                    string act = (e.doAction ?? "").Trim().ToUpperInvariant();
                    string st = (e.status ?? "").Trim().ToUpperInvariant();
                    if (st == "BURN" && (act == "APPLY_STATUS" || act == "GAIN_STATUS" ||
                                         act == "CONSUME_STATUS" || act == "DOUBLE_STATUS")) burn = true;
                    if (st == "CHAIN" && (act == "APPLY_STATUS" || act == "GAIN_STATUS")) chain = true;
                    if (act == "GAIN_BLOCK") block = true;
                    if (act == "HEAL") heal = true;
                    if (e.hits > maxHits) maxHits = e.hits;
                }
            }

            if (burn) return CardCategory.Burn;
            if (chain || maxHits >= 2) return CardCategory.Chain;
            if (block || heal) return CardCategory.Defense;
            if (card.element == CardElement.Earth || card.element == CardElement.Fragment) return CardCategory.Fragment;
            return CardCategory.Neutral;
        }

        // 특성 x[6] 산출 — 실제 플레이 패턴(사용 빈도/평균 코스트/각성 활용)
        static float[] BuildFeatures()
        {
            var run = RunDeckState.Instance;
            if (run == null) return new float[] { 0f, 0f, 0f, 0f, 0.5f, 0f };

            float f1 = run.BurnUseRatio;
            float f2 = run.FragmentUseRatio;
            float f3 = run.ChainUseRatio;
            float f4 = run.DefenseWindowRatio;
            float f5 = Mathf.Clamp01((3f - run.AvgUsedCost) / 2f);
            float f7 = run.NonAwakenCardUses > 0
                ? Mathf.Min(1f, run.AwakenActivations / (run.NonAwakenCardUses / 15f)) : 0f;

            return new float[] { f1, f2, f3, f4, f5, f7 };
        }

        // 컨텍스트 c[8] 산출(HP/손패 구성/손패 수)
        static float[] BuildContext(CardDeckSystem deck, EnemyStat enemyStat, Player player, out int handCount)
        {
            float enemyHp = (enemyStat != null && enemyStat.maxHp > 0f)
                ? Mathf.Clamp01(enemyStat.currentHp / enemyStat.maxHp) : 1f;
            float playerHp = (player != null && player.maxHp > 0)
                ? Mathf.Clamp01((float)player.currentHp / player.maxHp) : 1f;

            handCount = deck != null ? deck.HandCount : 0;
            int hf = 0, hfr = 0, hc = 0, hd = 0, hn = 0;
            if (deck != null)
            {
                var hand = deck.Hand;
                for (int i = 0; i < hand.Count; i++)
                {
                    switch (Classify(hand[i].data))
                    {
                        case CardCategory.Burn: hf++; break;
                        case CardCategory.Fragment: hfr++; break;
                        case CardCategory.Chain: hc++; break;
                        case CardCategory.Defense: hd++; break;
                        default: hn++; break;
                    }
                }
            }
            float inv = handCount > 0 ? 1f / handCount : 0f;
            return new float[]
            {
                enemyHp, playerHp,
                hf * inv, hfr * inv, hc * inv, hd * inv, hn * inv,
                Mathf.Min(handCount / 10f, 1f)
            };
        }

        // 동료 공격 임박으로 보는 게이지 비율
        const float IMMINENT_GAUGE_RATIO = 0.8f;

        // 파티 컨텍스트 t[TEAM] 산출 — self 기준으로 '동료'(self 제외 생존 적) 상황을 본다.
        // 동료가 없으면(1마리 전투) 전부 0 → 0에서 출발한 팀 가중치가 1마리 판단을 바꾸지 않는다.
        public static float[] BuildTeamContext(EnemyController self)
        {
            var t = new float[EnemyAiModel.TEAM];
            var alive = new List<EnemyController>();
            EnemyCombatParty.CollectAlive(alive);

            int allies = 0;
            float weakest = 0f;     // 가장 약한 동료의 손상도(1 - HP비율)
            bool imminent = false, buffed = false;
            for (int i = 0; i < alive.Count; i++)
            {
                var e = alive[i];
                if (e == null || e == self) continue;
                allies++;
                var st = e.GetComponent<EnemyStat>();
                if (st != null)
                {
                    if (st.maxHp > 0f) weakest = Mathf.Max(weakest, 1f - Mathf.Clamp01(st.currentHp / st.maxHp));
                    if (GaugeRatio(st) >= IMMINENT_GAUGE_RATIO) imminent = true;
                }
                if (e.IsNextAttackBuffed) buffed = true;
            }
            if (allies == 0) return t;

            t[0] = Mathf.Clamp01(allies / 2f);
            t[1] = weakest;
            t[2] = EnemyCombatParty.CurrentTarget == self ? 1f : 0f;
            t[3] = imminent ? 1f : 0f;
            t[4] = buffed ? 1f : 0f;
            return t;
        }

        // 행동 게이지 진행 비율(0~1)
        public static float GaugeRatio(EnemyStat st)
        {
            if (st == null || st.GaugeMaxSteps <= 0) return 0f;
            return Mathf.Clamp01(st.GaugeStep / (float)st.GaugeMaxSteps);
        }

        // 회복 대상 — HP 비율이 가장 낮은 생존 적(자신 포함). 없으면 self.
        public static EnemyController PickRecoverTarget(EnemyController self)
        {
            var alive = new List<EnemyController>();
            EnemyCombatParty.CollectAlive(alive);
            EnemyController best = self;
            float bestRatio = HpRatio(self);
            for (int i = 0; i < alive.Count; i++)
            {
                float r = HpRatio(alive[i]);
                if (r < bestRatio) { bestRatio = r; best = alive[i]; }
            }
            return best;
        }

        // 강화 대상 — 아직 강화되지 않은 생존 적 중 다음 공격이 가장 빠른(게이지 비율 최대) 적. 없으면 null.
        public static EnemyController PickEnhanceTarget(EnemyController self)
        {
            var alive = new List<EnemyController>();
            EnemyCombatParty.CollectAlive(alive);
            if (self != null && self.IsAlive && !alive.Contains(self)) alive.Add(self);
            EnemyController best = null;
            float bestGauge = -1f;
            for (int i = 0; i < alive.Count; i++)
            {
                var e = alive[i];
                if (e == null || e.IsNextAttackBuffed) continue;
                float g = GaugeRatio(e.GetComponent<EnemyStat>());
                // 동률이면 자신을 우선(1마리 전투·동시 게이지에서 기존 동작 유지)
                if (g > bestGauge || (Mathf.Approximately(g, bestGauge) && e == self)) { bestGauge = g; best = e; }
            }
            return best;
        }

        static float HpRatio(EnemyController e)
        {
            if (e == null) return 2f;
            var st = e.GetComponent<EnemyStat>();
            if (st == null || st.maxHp <= 0f || !st.IsAlive) return 2f;
            return Mathf.Clamp01(st.currentHp / st.maxHp);
        }

        // 저주 속성 — 현재 손패에 가장 많은 속성(불/물/바람/땅). 동률은 무작위, 손패에 없으면 4속성 중 무작위.
        public static CardElement PickCurseElement(CardDeckSystem deck)
        {
            CardElement[] elements = { CardElement.Fire, CardElement.Water, CardElement.Wind, CardElement.Earth };
            var counts = new int[elements.Length];
            if (deck != null)
            {
                var hand = deck.Hand;
                for (int i = 0; i < hand.Count; i++)
                {
                    if (hand[i] == null) continue;
                    int idx = System.Array.IndexOf(elements, hand[i].Element);
                    if (idx >= 0) counts[idx]++;
                }
            }
            int max = 0;
            for (int i = 0; i < counts.Length; i++) max = Mathf.Max(max, counts[i]);
            var best = new List<CardElement>();
            for (int i = 0; i < counts.Length; i++)
                if (max == 0 || counts[i] == max) best.Add(elements[i]);
            return best[Random.Range(0, best.Count)];
        }

        // 퍼지 소속도 μ[5] 계산(마할라노비스 거리 기반)
        static float[] FuzzyMembership(float[] x)
        {
            int K = EnemyAiModel.TYPES, D = EnemyAiModel.FEAT;
            var inv = new float[K];
            float sum = 0f;
            float power = -1f / (EnemyAiModel.M - 1f);
            var diff = new float[D];
            for (int k = 0; k < K; k++)
            {
                for (int d = 0; d < D; d++) diff[d] = x[d] - EnemyAiModel.Centroids[k, d];
                float dist2 = MahalanobisSq(diff, EnemyAiModel.CovInvs[k]);
                dist2 = Mathf.Max(dist2, 1e-12f);
                inv[k] = Mathf.Pow(dist2, power);
                sum += inv[k];
            }
            var mu = new float[K];
            for (int k = 0; k < K; k++) mu[k] = sum > 0f ? inv[k] / sum : 1f / K;
            return mu;
        }

        // 마할라노비스 제곱 거리 diff·A·diff
        static float MahalanobisSq(float[] diff, float[,] A)
        {
            int n = diff.Length;
            float s = 0f;
            for (int i = 0; i < n; i++)
            {
                float row = 0f;
                for (int j = 0; j < n; j++) row += A[i, j] * diff[j];
                s += diff[i] * row;
            }
            return s;
        }

        // 행동별 종합 가치 Q_total[6] 계산
        static float[] QTotal(float[] mu, float[] ctx)
        {
            var q = new float[EnemyAiModel.ACTIONS];
            for (int a = 0; a < EnemyAiModel.ACTIONS; a++)
            {
                float v = EnemyAiModel.QBias[a];
                for (int i = 0; i < EnemyAiModel.TYPES; i++) v += mu[i] * EnemyAiModel.QTypeWeights[i, a];
                for (int j = 0; j < EnemyAiModel.CTX; j++) v += ctx[j] * EnemyAiModel.QContextWeights[j, a];
                q[a] = v;
            }
            return q;
        }

        // 가용성 마스크 산출 — 상태의존(self-state) + 몬스터별 허용 방해행동(allowed) 반영
        static bool[] AvailabilityMask(int handCount, bool recoverReady,
                                       bool curseActive, bool enhanceActive, int awakenGauge,
                                       bool[] allowed)
        {
            var m = new bool[EnemyAiModel.ACTIONS];
            for (int a = 0; a < m.Length; a++)
                m[a] = (allowed == null || a >= allowed.Length) ? true : allowed[a];
            if (curseActive) m[0] = false;
            if (awakenGauge <= 0) m[2] = false;
            if (enhanceActive) m[3] = false;
            if (!recoverReady) m[4] = false;
            if (handCount < 2) m[5] = false;
            return m;
        }

        // 현재 상태로 방해행동을 결정(epsilon 탐험 포함).
        // allowed: 몬스터별 허용 방해행동 마스크(길이 6). null이면 6종 전체 허용.
        public static AiDecision Decide(CardDeckSystem deck, EnemyStat enemyStat, Player player,
                                        bool recoverReady, float epsilon, bool onlineLearning,
                                        bool curseActive, bool enhanceActive, int awakenGauge,
                                        bool[] allowed = null, float[] team = null, bool publish = true,
                                        float[] selectBias = null)
        {
            float[] x = BuildFeatures();
            float[] c = BuildContext(deck, enemyStat, player, out int handCount);
            float[] mu = FuzzyMembership(x);
            if (team == null || team.Length != EnemyAiModel.TEAM) team = new float[EnemyAiModel.TEAM];
            // 오프라인 베이스에는 팀 가중치가 없다(=0). 팀 입력은 온라인 학습 가중치로만 반영된다.
            float[] q = onlineLearning ? OnlineQLearner.QTotal(mu, c, team) : QTotal(mu, c);
            bool[] mask = AvailabilityMask(handCount, recoverReady, curseActive, enhanceActive, awakenGauge, allowed);

            // 상태의존 마스크로 모든 행동이 막히면, 몬스터 허용 목록 내에서만 폴백(허용도 없으면 탈진)
            int Fallback()
            {
                if (allowed != null)
                {
                    for (int a = 0; a < EnemyAiModel.ACTIONS; a++)
                        if (a < allowed.Length && allowed[a]) return a;
                }
                return 1;
            }

            int action;
            bool explored = false;
            if (epsilon > 0f && Random.value < epsilon)
            {
                var avail = new List<int>();
                for (int a = 0; a < EnemyAiModel.ACTIONS; a++) if (mask[a]) avail.Add(a);
                action = avail.Count > 0 ? avail[Random.Range(0, avail.Count)] : Fallback();
                explored = true;
            }
            else
            {
                action = -1;
                float best = float.NegativeInfinity;
                for (int a = 0; a < EnemyAiModel.ACTIONS; a++)
                {
                    if (!mask[a]) continue;
                    float v = q[a] + (selectBias != null && a < selectBias.Length ? selectBias[a] : 0f);
                    if (v > best) { best = v; action = a; }
                }
                if (action < 0)
                {
                    for (int a = 0; a < EnemyAiModel.ACTIONS; a++) if (mask[a]) { action = a; break; }
                    if (action < 0) action = Fallback();
                }
            }

            var decision = new AiDecision
            {
                action = action,
                features = x,
                context = c,
                team = team,
                membership = mu,
                q = q,
                bias = selectBias,
                mask = mask,
                handCount = handCount,
                recoverReady = recoverReady,
                explored = explored
            };
            if (publish) AiDebug.PublishDecision(decision); // 파티 조율용 사전 평가는 디버그 게시 안 함
            return decision;
        }

        // 휴리스틱 보상 — 유형/상황에 적합하면 +1, 아니면 -1
        public static float HeuristicReward(AiDecision d)
        {
            if (d.membership == null || d.context == null) return 0f;
            int type = ArgMax(d.membership);
            return ActionIsGood(type, d.action, d.context[0], d.handCount, d.context) ? 1f : -1f;
        }

        // 유형/컨텍스트 대비 행동 적합성 판정
        static bool ActionIsGood(int type, int a, float enemyHp, int handCount, float[] ctx)
        {
            if (a == 5 && handCount >= 4) return true;
            if (a == 4 && enemyHp <= 0.3f) return true;

            if (!IsTypeCorrect(type, a)) return false;
            if (a == 0)
            {
                int attr = CurseAttrCtxIndex(type);
                return attr >= 0 && ctx[attr] >= 0.25f;
            }
            if (a == 5) return handCount >= 2;
            if (a == 4) return enemyHp <= 0.5f;
            return true;
        }

        // 유형별 알맞은 행동인지 판정
        static bool IsTypeCorrect(int type, int a)
        {
            switch (type)
            {
                case 0: return a == 0;
                case 1: return a == 1;
                case 2: return a == 0 || a == 3 || a == 5;
                case 3: return a == 2;
                case 4: return a == 3 || a == 4;
                default: return false;
            }
        }

        // 유형이 압박하는 속성의 컨텍스트 인덱스(저주 유효성용)
        static int CurseAttrCtxIndex(int type)
        {
            switch (type)
            {
                case 0: return 2;
                case 1: return 3;
                case 2: return 4;
                case 4: return 5;
                default: return -1;
            }
        }

        // 최댓값 인덱스 반환
        static int ArgMax(float[] v)
        {
            int idx = 0; float best = v[0];
            for (int i = 1; i < v.Length; i++) if (v[i] > best) { best = v[i]; idx = i; }
            return idx;
        }
    }
}
