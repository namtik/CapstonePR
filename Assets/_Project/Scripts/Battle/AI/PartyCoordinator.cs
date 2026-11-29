using System.Collections.Generic;
using UnityEngine;

namespace Battle.AI
{
    // 파티 조율(다수 전투 3단계) — 같은 타이밍에 방해행동을 하는 적들의 행동 조합을 한 번에 결정한다.
    // 점수 = Σ 각 적의 Q(행동) + Σ 쌍별 시너지 − 같은 행동 중복 감점. 적 n마리 × 행동 6종을 전수 탐색(3마리 216개).
    public static class PartyCoordinator
    {
        public const int MAX_MEMBERS = 4;          // 전수 탐색 상한(6^4 = 1296)
        public const float DUPLICATE_PENALTY = 0.4f; // 같은 행동을 겹쳐 쓸 때 쌍마다 감점

        // 시너지 학습(팀 보상) — 베이스 값에서 출발해 협공 성과로 조금씩 조정, 베이스로 당겨 과적합 방지
        public const float SYN_LR = 0.2f;           // 학습률
        public const float SYN_REG = 0.05f;         // 베이스로 당기는 강도
        public const float SYN_TARGET_SCALE = 0.5f; // 팀 보상 t(−1~1) → 목표 시너지 0.5·t
        public const float SYN_MIN = -0.3f, SYN_MAX = 0.6f;

        // 행동 인덱스: 0 저주 / 1 탈진 / 2 흡수 / 3 강화 / 4 회복 / 5 버리기
        static readonly float[,] BaseSynergy = BuildSynergy(); // 규칙으로 정한 초기값(학습의 기준점)
        static float[,] _synergy;                              // 온라인 값(세션 단위)

        // 매 Play 시작 시 베이스로 초기화(OnlineQLearner와 같은 수명)
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void OnSessionStart() => ResetToBase();

        public static void ResetToBase() => _synergy = (float[,])BaseSynergy.Clone();

        static float[,] Synergy { get { if (_synergy == null) ResetToBase(); return _synergy; } }

        // 개발용 비교 실험 — 학습된 시너지 S 저장·복원
        public static float[,] SaveSynergy() => (float[,])Synergy.Clone();
        public static void RestoreSynergy(float[,] s) { if (s != null) _synergy = (float[,])s.Clone(); }

        // 학습 대상 시너지 쌍인지(규칙 표에 있는 4쌍)
        public static bool IsSynergyPair(int a, int b) => a != b && BaseSynergy[a, b] > 0f;

        // 팀 보상 t로 시너지 S(a,b) 갱신 후 새 값 반환:  S ← S + η(0.5t − S) + λ(S_base − S)
        public static float ObserveTeamReward(int a, int b, float t)
        {
            if (!IsSynergyPair(a, b)) return PairScore(a, b);
            float s = Synergy[a, b];
            float target = SYN_TARGET_SCALE * Mathf.Clamp(t, -1f, 1f);
            s += SYN_LR * (target - s) + SYN_REG * (BaseSynergy[a, b] - s);
            s = Mathf.Clamp(s, SYN_MIN, SYN_MAX);
            Synergy[a, b] = s; Synergy[b, a] = s;
            return s;
        }

        static float[,] BuildSynergy()
        {
            var s = new float[EnemyAiModel.ACTIONS, EnemyAiModel.ACTIONS];
            void Pair(int a, int b, float v) { s[a, b] = v; s[b, a] = v; }
            Pair(3, 5, 0.30f); // 강화 + 버리기 — 막을 카드를 버리게 한 뒤 강공
            Pair(2, 1, 0.25f); // 흡수 + 탈진 — 각성 게이지를 깎고 덱을 흐려 각성을 늦춤
            Pair(0, 5, 0.20f); // 저주 + 버리기 — 선택지를 줄여 저주 속성 카드를 쓰게 만듦
            Pair(4, 3, 0.15f); // 회복 + 강화 — 한 마리는 버티고 한 마리는 몰아침
            return s;
        }

        // 두 행동 사이의 시너지(같은 행동이면 중복 감점)
        public static float PairScore(int a, int b) =>
            a == b ? -DUPLICATE_PENALTY : Synergy[a, b];

        // 시너지 이름(로그·연출용). 없으면 null
        public static string SynergyName(int a, int b)
        {
            if (a > b) { int t = a; a = b; b = t; }
            if (a == 3 && b == 5) return "강화+버리기";
            if (a == 1 && b == 2) return "흡수+탈진";
            if (a == 0 && b == 5) return "저주+버리기";
            if (a == 3 && b == 4) return "회복+강화";
            return null;
        }

        public struct Result
        {
            public int[] actions;   // 멤버별 행동(-1 = 가능한 행동 없음)
            public float score;     // 최고 조합 점수
            public float synergy;   // 그중 시너지·중복 합(0이면 협동 효과 없음)
        }

        // q[i], mask[i]: 멤버 i의 행동가치·가용 마스크. 저주는 플레이어 전체에 걸리므로 조합당 1회만 허용.
        public static Result Plan(IList<float[]> q, IList<bool[]> mask)
        {
            int n = System.Math.Min(q.Count, MAX_MEMBERS);
            var cur = new int[n];
            var best = new Result { actions = new int[n], score = float.NegativeInfinity };
            for (int i = 0; i < n; i++) best.actions[i] = -1;
            Search(0, n, q, mask, cur, 0f, ref best);
            if (float.IsNegativeInfinity(best.score)) best.score = 0f;
            return best;
        }

        static void Search(int i, int n, IList<float[]> q, IList<bool[]> mask, int[] cur, float qSum, ref Result best)
        {
            if (i == n)
            {
                float syn = 0f;
                for (int a = 0; a < n; a++)
                    for (int b = a + 1; b < n; b++)
                        if (cur[a] >= 0 && cur[b] >= 0) syn += PairScore(cur[a], cur[b]);
                float total = qSum + syn;
                if (total > best.score)
                {
                    best.score = total;
                    best.synergy = syn;
                    System.Array.Copy(cur, best.actions, n);
                }
                return;
            }

            bool any = false;
            for (int a = 0; a < EnemyAiModel.ACTIONS; a++)
            {
                if (mask[i] == null || a >= mask[i].Length || !mask[i][a]) continue;
                if (a == 0 && ContainsBefore(cur, i, 0)) continue; // 저주는 조합당 1회
                any = true;
                cur[i] = a;
                Search(i + 1, n, q, mask, cur, qSum + q[i][a], ref best);
            }
            if (!any)
            {
                cur[i] = -1; // 이 멤버는 고를 행동이 없음 — 개별 판단에 맡긴다
                Search(i + 1, n, q, mask, cur, qSum, ref best);
            }
        }

        static bool ContainsBefore(int[] cur, int upto, int action)
        {
            for (int k = 0; k < upto; k++) if (cur[k] == action) return true;
            return false;
        }
    }
}
