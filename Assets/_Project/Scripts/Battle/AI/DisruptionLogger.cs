using System;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace Battle.AI
{
    // 방해행동 결정을 CSV로 기록(오프라인 재학습용 실데이터 수집)
    // - ai_logs/run_<시각>.csv            : 결정 한 줄(상태·행동). 앞 16열은 기존 스키마 그대로(기존 Python 로더 호환), 뒤에 열 추가
    // - ai_logs/rewards/run_<시각>_rewards.csv : 결정별 효과 추적 보상과 TD용 다음 결정 ID(decision_id로 결정 파일과 조인)
    // - ai_logs/rewards/run_<시각>_synergy.csv : 협공(시너지 쌍) 팀 보상
    // 보상 파일은 하위 폴더에 두어, ai_logs/*.csv만 읽는 기존 학습 스크립트에 섞이지 않게 한다.
    public static class DisruptionLogger
    {
        const string HEADER =
            "f1,f2,f3,f4,f5,f7,enemy_hp,player_hp,hand_fire,hand_frag,hand_chain,hand_def,hand_null,hand_count,recover_ready,action," +
            "decision_id,monster,team_allies,team_ally_weak,team_targeted,team_ally_imminent,team_ally_buffed,explored,coordinated"; // 결정 CSV 헤더

        const string REWARD_HEADER = "decision_id,action,reward,kind,next_decision_id,terminal"; // 보상 CSV 헤더
        const string SYNERGY_HEADER = "action_a,action_b,team_reward,synergy_before,synergy_after"; // 협공 CSV 헤더

        static string _path;         // 결정 로그 파일 경로
        static string _rewardPath;   // 보상 로그 파일 경로
        static string _synergyPath;  // 협공 로그 파일 경로
        static bool _failed;         // 로그 초기화 실패 플래그
        static int _nextId;          // 다음 결정 ID(세션 내 1부터)

        // Play 시작마다 새 파일·새 ID로 시작(도메인 리로드를 꺼 둔 에디터에서도 이전 세션 파일에 이어 쓰지 않게)
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetSession()
        {
            _path = _rewardPath = _synergyPath = null;
            _failed = false;
            _nextId = 0;
        }

        // 로그 파일/디렉터리 준비(최초 1회)
        static void Ensure()
        {
            if (_path != null || _failed) return;
            try
            {
                string dir = Path.Combine(Application.persistentDataPath, "ai_logs");
                string rewardDir = Path.Combine(dir, "rewards");
                Directory.CreateDirectory(rewardDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                _path = Path.Combine(dir, $"run_{stamp}.csv");
                _rewardPath = Path.Combine(rewardDir, $"run_{stamp}_rewards.csv");
                _synergyPath = Path.Combine(rewardDir, $"run_{stamp}_synergy.csv");
                File.WriteAllText(_path, HEADER + "\n");
                File.WriteAllText(_rewardPath, REWARD_HEADER + "\n");
                File.WriteAllText(_synergyPath, SYNERGY_HEADER + "\n");
                Debug.Log($"[적AI] 방해행동 로그 시작: {_path}");
            }
            catch (Exception e)
            {
                _failed = true;
                _path = null;
                Debug.LogWarning($"[적AI] 로그 초기화 실패 — 로깅 비활성: {e.Message}");
            }
        }

        static string ActionName(int a) =>
            (a >= 0 && a < EnemyAiModel.ActionNames.Length) ? EnemyAiModel.ActionNames[a] : "unknown";

        static float At(float[] v, int i) => (v != null && i < v.Length) ? v[i] : 0f;

        // 한 번의 결정을 CSV 한 줄로 기록하고 결정 ID를 돌려준다(실패 시 0)
        public static int Log(AiDecision d, string monster, bool coordinated)
        {
            Ensure();
            if (_path == null) return 0;
            try
            {
                int id = ++_nextId;
                float[] f = d.features;
                float[] c = d.context;
                float[] t = d.team;
                string name = string.IsNullOrEmpty(monster) ? "unknown" : monster.Replace(",", " ");

                string row = string.Format(CultureInfo.InvariantCulture,
                    "{0:F4},{1:F4},{2:F4},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9:F4},{10:F4},{11:F4},{12:F4},{13},{14},{15}," +
                    "{16},{17},{18:F4},{19:F4},{20:F4},{21:F4},{22:F4},{23},{24}",
                    f[0], f[1], f[2], f[3], f[4], f[5],
                    c[0], c[1], c[2], c[3], c[4], c[5], c[6],
                    d.handCount, d.recoverReady ? 1 : 0, ActionName(d.action),
                    id, name, At(t, 0), At(t, 1), At(t, 2), At(t, 3), At(t, 4),
                    d.explored ? 1 : 0, coordinated ? 1 : 0);

                File.AppendAllText(_path, row + "\n");
                return id;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[적AI] 로그 기록 실패: {e.Message}");
                return 0;
            }
        }

        // 결정 하나의 확정 보상을 기록한다.
        // kind: immediate(즉시형) / delayed(지연형). nextId: TD용 같은 몬스터의 다음 결정 ID(없으면 -1).
        // terminal: 다음 결정 없이 끝남(몬스터 사망·전투 종료). nextId=-1·terminal=0이면 γ=0 모드라 다음 결정을 추적하지 않은 것.
        public static void LogReward(int decisionId, int action, float reward, bool immediate, int nextId, bool terminal)
        {
            if (decisionId <= 0 || _rewardPath == null) return;
            try
            {
                string row = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:F4},{3},{4},{5}",
                    decisionId, ActionName(action), reward, immediate ? "immediate" : "delayed",
                    nextId > 0 ? nextId : -1, terminal ? 1 : 0);
                File.AppendAllText(_rewardPath, row + "\n");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[적AI] 보상 로그 기록 실패: {e.Message}");
            }
        }

        // 협공(시너지 쌍) 팀 보상을 기록한다
        public static void LogSynergy(int a, int b, float teamReward, float before, float after)
        {
            Ensure();
            if (_synergyPath == null) return;
            try
            {
                string row = string.Format(CultureInfo.InvariantCulture, "{0},{1},{2:F4},{3:F4},{4:F4}",
                    ActionName(a), ActionName(b), teamReward, before, after);
                File.AppendAllText(_synergyPath, row + "\n");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[적AI] 협공 로그 기록 실패: {e.Message}");
            }
        }
    }
}
