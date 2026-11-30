# -*- coding: utf-8 -*-
"""
1) 데이터 생성: 기존 베이스로 시뮬레이션 전투를 돌려 DisruptionLogger 형식 CSV를 만든다.
2) 오프라인 재학습: 로그의 효과 추적 보상 + 다음 결정 ID로 Fitted Q-Iteration(TD 목표, 능선 회귀).
3) 실험 B: 기존 베이스 vs 재학습 베이스(온라인 학습 끔, 탐험 0) — 베이스 자체의 품질.
4) 실험 C: 단일 vs 합동(조율 끔) vs 합동(조율 켬) — 게임 설정(온라인 학습 켬, ε 0.15).
결과는 results/ 에 JSON·CSV로 저장한다.
"""
import os, csv, json, glob
import numpy as np
import aisim as S

ROOT = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(ROOT, 'data', 'ai_logs')
OUT = os.path.join(ROOT, 'results')
os.makedirs(OUT, exist_ok=True)
BASE = S.load_model()


def ci95(v):
    v = np.asarray(v, float)
    return float(v.mean()), float(1.96 * v.std(ddof=1) / np.sqrt(len(v))) if len(v) > 1 else 0.0


# ───────────── 1) 데이터 생성 ─────────────
def generate(battles_per=60, eps=0.3):
    for f in glob.glob(os.path.join(DATA, '**', '*.csv'), recursive=True):
        os.remove(f)
    seed = 1000
    for arch in S.TYPES:
        for n in (1, 3):
            rng = np.random.RandomState(seed)
            seed += 1
            log = S.Logger(DATA, f'sim_{S.TYPES.index(arch)}_{n}')
            log.ptype = arch
            L = S.QLearner(BASE, rng, online=False)
            syn = S.Synergy()
            for _ in range(battles_per):
                S.Battle(arch, n, L, syn, rng, coord=True, logger=log, eps=eps).run()
            log.close()


# ───────────── 2) 오프라인 재학습 ─────────────
def load_logs():
    rows = []
    for fp in sorted(glob.glob(os.path.join(DATA, 'sim_*.csv'))):
        name = os.path.splitext(os.path.basename(fp))[0]
        dec = {}
        with open(fp, encoding='utf-8') as f:
            for r in csv.DictReader(f):
                x = np.array([float(r[k]) for k in ['f1', 'f2', 'f3', 'f4', 'f5', 'f7']])
                c = np.array([float(r[k]) for k in ['enemy_hp', 'player_hp', 'hand_fire', 'hand_frag',
                                                     'hand_chain', 'hand_def', 'hand_null']] +
                             [min(float(r['hand_count']) / 10, 1)])
                p = np.array([float(r[k]) for k in ['team_allies', 'team_ally_weak', 'team_targeted',
                                                     'team_ally_imminent', 'team_ally_buffed']])
                s = np.concatenate([S.membership(x, BASE), c, p])
                dec[int(r['decision_id'])] = (s, S.ACTIONS.index(r['action']))
        with open(os.path.join(DATA, 'rewards', f'{name}_rewards.csv'), encoding='utf-8') as f:
            for r in csv.DictReader(f):
                did, nid = int(r['decision_id']), int(r['next_decision_id'])
                if did not in dec:
                    continue
                s, a = dec[did]
                s2 = dec[nid][0] if nid > 0 and nid in dec else None
                rows.append((s, a, float(r['reward']), s2))
    return rows


def fqi(rows, iters=25, ridge=2.0, gamma=S.GAMMA):
    """Fitted Q-Iteration: 행동별 능선 회귀(편향 포함), 목표 = r + γ max Q(s')."""
    D = S.K + S.C + S.T
    W = np.zeros((D, 6))
    b = np.zeros(6)
    X = np.array([r[0] for r in rows])
    A = np.array([r[1] for r in rows])
    R = np.array([r[2] for r in rows])
    has2 = np.array([r[3] is not None for r in rows])
    X2 = np.array([r[3] if r[3] is not None else np.zeros(D) for r in rows])
    for _ in range(iters):
        q2 = X2 @ W + b
        y = R + gamma * np.where(has2, q2.max(axis=1), 0.0)
        y = np.clip(y, -2, 2)
        for a in range(6):
            m = A == a
            if m.sum() < 5:
                continue
            Xa = np.hstack([X[m], np.ones((m.sum(), 1))])
            reg = ridge * np.eye(D + 1)
            reg[-1, -1] = 1e-6
            sol = np.linalg.solve(Xa.T @ Xa + reg, Xa.T @ y[m])
            W[:, a], b[a] = sol[:-1], sol[-1]
    model = dict(BASE)
    model.update(Wt=W[:S.K], Wc=W[S.K:S.K + S.C], Wp=W[S.K + S.C:], b=b)
    # 적합도: 행동별 TD 목표에 대한 R²
    q = (X @ W + b)[np.arange(len(A)), A]
    r2 = 1 - np.sum((y - q) ** 2) / np.sum((y - y.mean()) ** 2)
    return model, float(r2)


# ───────────── 실험 공통 ─────────────
def run_sessions(model, arch, n, coord, online, eps, sessions, battles, seed):
    per_battle = []
    syn_end = []
    for s in range(sessions):
        rng = np.random.RandomState(seed + s)
        L = S.QLearner(model, rng, online=online)
        syn = S.Synergy()
        for bi in range(battles):
            st = S.Battle(arch, n, L, syn, rng, coord=coord, eps=eps).run()
            st = dict(st)
            st['acts'] = st['acts'].tolist()
            st['battle_index'] = bi
            st['drift'] = L.drift()
            per_battle.append(st)
        syn_end.append(syn.S.copy())
    return per_battle, np.mean(syn_end, axis=0)


def summarize(rows):
    hp = ci95([r['hp_lost'] for r in rows])
    rsum = sum(r['reward_sum'] for r in rows)
    rcnt = sum(r['rewards'] for r in rows)
    per_r = [r['reward_sum'] / r['rewards'] for r in rows if r['rewards'] > 0]
    acts = np.sum([r['acts'] for r in rows], axis=0)
    combos = sum(r['combos'] for r in rows)
    return dict(
        battles=len(rows),
        win=float(np.mean([r['win'] for r in rows])),
        hp_lost=hp[0], hp_lost_ci=hp[1],
        reward=rsum / max(rcnt, 1), reward_ci=ci95(per_r)[1],
        decisions=float(np.mean([r['decisions'] for r in rows])),
        cards=float(np.mean([r['cards'] for r in rows])),
        curse_hits=float(np.mean([r['curse_hits'] for r in rows])),
        awakens=float(np.mean([r['awakens'] for r in rows])),
        combos=float(np.mean([r['combos'] for r in rows])),
        team_reward=(sum(r['team_reward_sum'] for r in rows) / combos) if combos else None,
        coordinated=float(np.mean([r['coordinated'] for r in rows])),
        linger=float(np.mean([r['linger'] for r in rows])),
        act_share=(acts / max(acts.sum(), 1)).round(4).tolist(),
        drift_end=float(np.mean([r['drift'] for r in rows if r['battle_index'] == max(x['battle_index'] for x in rows)])),
    )


def main():
    print('[1] 데이터 생성…')
    generate()
    rows = load_logs()
    n_dec = len(rows)
    n_next = sum(1 for r in rows if r[3] is not None)
    print(f'    결정+보상 {n_dec}건 (다음 결정 연결 {n_next}건)')

    print('[2] 오프라인 재학습(FQI)…')
    new_model, r2 = fqi(rows)
    np.savez(os.path.join(OUT, 'retrained_weights.npz'), Wt=new_model['Wt'], Wc=new_model['Wc'],
             Wp=new_model['Wp'], b=new_model['b'])
    print(f'    R² = {r2:.3f}')

    print('[3] 실험 B: 기존 vs 재학습 베이스(온라인 끔, 탐험 0)…')
    expB = {}
    for label, model in (('기존 베이스', BASE), ('재학습 베이스', new_model)):
        for n in (1, 3):
            for arch in S.TYPES:
                rows_, _ = run_sessions(model, arch, n, coord=True, online=False, eps=0.0,
                                        sessions=20, battles=10, seed=50000 + S.TYPES.index(arch) * 100 + n)
                expB[f'{label}|{n}|{arch}'] = summarize(rows_)
                print(f'    {label} {n}마리 {arch}: 피해 {expB[f"{label}|{n}|{arch}"]["hp_lost"]:.3f}, 보상 {expB[f"{label}|{n}|{arch}"]["reward"]:.3f}')

    print('[4] 실험 C: 단일 vs 합동(조율 끔/켬), 게임 설정…')
    expC, synC, curves, hp_curves, sess_hp = {}, {}, {}, {}, {}
    SESS = 20   # 덱(플레이어 유형)마다 20세션 × 10전투 = 200전투
    conds = [('단일', 1, True), ('합동·조율 끔', 3, False), ('합동·조율 켬', 3, True)]
    for label, n, coord in conds:
        allrows = []
        for arch in S.TYPES:
            rows_, syn_end = run_sessions(BASE, arch, n, coord=coord, online=True, eps=S.EPSILON,
                                          sessions=SESS, battles=10, seed=90000 + S.TYPES.index(arch) * 100)
            expC[f'{label}|{arch}'] = summarize(rows_)
            sess_hp[(label, arch)] = np.array([r['hp_lost'] for r in rows_]).reshape(SESS, 10)
            allrows += rows_
            if label == '합동·조율 켬':
                synC[arch] = syn_end
        expC[f'{label}|전체'] = summarize(allrows)
        curves[label] = [float(np.mean([r['reward_sum'] / r['rewards'] for r in allrows
                                        if r['battle_index'] == i and r['rewards'] > 0])) for i in range(10)]
        hp_curves[label] = [float(np.mean([r['hp_lost'] for r in allrows if r['battle_index'] == i])) for i in range(10)]
        s = expC[f'{label}|전체']
        print(f'    {label}: 피해 {s["hp_lost"]:.3f}±{s["hp_lost_ci"]:.3f}, 보상 {s["reward"]:.3f}, 협공 {s["combos"]:.2f}, 조율 {s["coordinated"]:.2f}')

    # 조율 효과: 같은 덱·같은 시드 세션끼리 짝지은 피해율 차이(조율 켬 − 끔)
    def paired(sl):
        d = np.concatenate([sess_hp[('합동·조율 켬', a)][:, sl].mean(1) - sess_hp[('합동·조율 끔', a)][:, sl].mean(1)
                            for a in S.TYPES])
        return ci95(d)
    coord_effect = dict(all=paired(slice(0, 10)), early=paired(slice(0, 5)), late=paired(slice(5, 10)),
                        per_deck={a: ci95(sess_hp[('합동·조율 켬', a)].mean(1) - sess_hp[('합동·조율 끔', a)].mean(1))
                                  for a in S.TYPES})
    print('    조율 효과(짝 비교):', {k: (round(v[0] * 100, 2), round(v[1] * 100, 2)) for k, v in coord_effect.items() if k != 'per_deck'})

    pairs = [(S.A_ENHANCE, S.A_DISCARD), (S.A_ABSORB, S.A_EXHAUST), (S.A_CURSE, S.A_DISCARD), (S.A_RECOVER, S.A_ENHANCE)]
    syn_table = {arch: {f'{S.ACTIONS[a]}+{S.ACTIONS[b]}': float(synC[arch][a, b]) for a, b in pairs} for arch in S.TYPES}

    json.dump(dict(data=dict(decisions=n_dec, linked=n_next, r2=r2), expB=expB, expC=expC,
                   synergy_end=syn_table, curves=curves, hp_curves=hp_curves, coord_effect=coord_effect),
              open(os.path.join(OUT, 'results.json'), 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    print('완료: results/results.json')


if __name__ == '__main__':
    main()
