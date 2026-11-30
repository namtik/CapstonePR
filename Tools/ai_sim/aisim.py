# -*- coding: utf-8 -*-
"""
사신도 적 AI 전투 시뮬레이터 (게임 코드 미러)

게임의 적 AI 판단·학습 코드를 Python으로 옮기고, 전투는 AI에 영향을 주는 규칙만 단순화해 재현한다.
- 미러(코드와 동일): FCM(GK, 마할라노비스, m=2) 소속도, Q 합성(유형·상황·팀 항), 가용성 마스크,
  ε-탐욕(0.15), 효과 추적 보상 6종, 온라인 학습(리플레이 256·4회 순차 SGD·η 0.02·λ 0.1·TD γ 0.6),
  팀 입력 p[5]와 팀 대상(회복·강화·저주 속성), 파티 조율(전수 탐색·중복 −0.4·저주 1회),
  시차 협공 보너스, 시너지 S 팀 보상 학습.
- 단순화(게임 전투 근사): 카드 효과·피해량, 덱·손패, 각성(카드 장수 기준), 플레이어 선택 정책.
가중치는 Assets/.../EnemyAiModel.cs 에서 그대로 읽는다.
"""
import os, re, csv, itertools
import numpy as np

ROOT = os.path.dirname(os.path.abspath(__file__))
MODEL_CS = os.path.join(ROOT, '..', '..', 'Assets', '_Project', 'Scripts', 'Battle', 'AI', 'EnemyAiModel.cs')

ACTIONS = ['curse', 'exhaust', 'absorb', 'enhance', 'recover', 'discard']
A_CURSE, A_EXHAUST, A_ABSORB, A_ENHANCE, A_RECOVER, A_DISCARD = range(6)
TYPES = ['화상형', '파편형', '연속타격형', '피버형', '안정형']
K, C, T = 5, 8, 5

# ── 게임 상수(코드와 동일) ──
EPSILON = 0.15
GAMMA = 0.6
LR, REG, BATCH, BUF = 0.02, 0.1, 4, 256
AWAKEN_INPUT = 10            # 각성 발동 속성 카드 수
ABSORB_AMOUNT = 2
ATTACK_AWAKEN_DRAIN = 5
CURSE_USES, CURSE_DMG = 2, 6
RECOVER_RATIO = 0.10
PROFILE_WINDOW = 15
IMMINENT = 0.8
DUP_PENALTY = 0.4
SYN_LR, SYN_REG, SYN_SCALE, SYN_MIN, SYN_MAX = 0.2, 0.05, 0.5, -0.3, 0.6
LINGER = {A_ABSORB: 5, A_RECOVER: 3, A_DISCARD: 2}
EXHAUST_LINGER = 12
# 시간 기반 상수 → 카드 사용 수로 환산(실플레이 약 2초/장 가정)
TRACK_TIMEOUT_CARDS = 12     # 지연형 추적 25초
COMBO_TIMEOUT_CARDS = 12     # 협공 추적 25초
AWAKEN_CARDS = 6             # 각성 7초 동안 쓰는 카드 수
COMBO_AWAKEN_WINDOW = 6      # 흡수+탈진 판정 창


# ───────────────────────── 모델 가중치 로드 ─────────────────────────
def _floats(text):
    return [float(x) for x in re.findall(r'-?\d+\.\d+(?:[eE]-?\d+)?', text)]


def load_model(path=MODEL_CS):
    s = open(path, encoding='utf-8').read()

    def block(name):
        i = s.index(name)
        j = s.index('};', i)
        return s[i:j]
    cent = np.array(_floats(block('Centroids =')), dtype=float).reshape(K, 6)
    cov = np.array(_floats(block('CovInvs =')), dtype=float).reshape(K, 6, 6)
    wt = np.array(_floats(block('QTypeWeights =')), dtype=float).reshape(K, 6)
    wc = np.array(_floats(block('QContextWeights =')), dtype=float).reshape(C, 6)
    m = re.search(r'QBias\s*=\s*\{([^}]*)\}', s)
    b = np.array(_floats(m.group(1)), dtype=float)
    return dict(cent=cent, cov=cov, Wt=wt, Wc=wc, Wp=np.zeros((T, 6)), b=b)


def membership(x, model):
    d = x[None, :] - model['cent']
    d2 = np.einsum('ki,kij,kj->k', d, model['cov'], d)
    d2 = np.maximum(d2, 1e-12)
    inv = d2 ** (-1.0)          # m=2 → −1/(m−1) = −1
    return inv / inv.sum()


# ───────────────────────── 온라인 학습기(OnlineQLearner 미러) ─────────────────────────
class QLearner:
    def __init__(self, base, rng, online=True):
        self.base = base
        self.Wt, self.Wc, self.Wp, self.b = (base['Wt'].copy(), base['Wc'].copy(),
                                             base['Wp'].copy(), base['b'].copy())
        self.buf = []
        self.rng = rng
        self.online = online

    def q(self, mu, c, p):
        return self.b + mu @ self.Wt + c @ self.Wc + p @ self.Wp

    def max_q(self, mu, c, p):
        return float(np.max(self.q(mu, c, p)))

    def observe_td(self, mu, c, p, a, r, nxt):
        if not self.online:
            return
        y = float(np.clip(r, -1, 1))
        if nxt is not None and GAMMA > 0:
            y += GAMMA * self.max_q(*nxt)
        y = float(np.clip(y, -2, 2))
        self.buf.append((np.concatenate([mu, c, p]), a, y))
        if len(self.buf) > BUF:
            self.buf.pop(0)
        n = len(self.buf)
        for _ in range(min(BATCH, n)):
            s, act, tgt = self.buf[self.rng.randint(n)]
            smu, sc, sp = s[:K], s[K:K + C], s[K + C:]
            pred = self.b[act] + smu @ self.Wt[:, act] + sc @ self.Wc[:, act] + sp @ self.Wp[:, act]
            err = pred - tgt
            self.Wt[:, act] -= LR * (err * smu + REG * (self.Wt[:, act] - self.base['Wt'][:, act]))
            self.Wc[:, act] -= LR * (err * sc + REG * (self.Wc[:, act] - self.base['Wc'][:, act]))
            self.Wp[:, act] -= LR * (err * sp + REG * (self.Wp[:, act] - self.base['Wp'][:, act]))
            self.b[act] -= LR * err

    def drift(self):
        return float(np.sqrt(sum(np.sum((getattr(self, k) - self.base[n]) ** 2)
                                 for k, n in (('Wt', 'Wt'), ('Wc', 'Wc'), ('Wp', 'Wp')))))


# ───────────────────────── 시너지(PartyCoordinator 미러) ─────────────────────────
BASE_SYN = np.zeros((6, 6))
for (a, b_, v) in [(A_ENHANCE, A_DISCARD, .30), (A_ABSORB, A_EXHAUST, .25),
                   (A_CURSE, A_DISCARD, .20), (A_RECOVER, A_ENHANCE, .15)]:
    BASE_SYN[a, b_] = BASE_SYN[b_, a] = v


class Synergy:
    def __init__(self):
        self.S = BASE_SYN.copy()

    def pair(self, a, b):
        return -DUP_PENALTY if a == b else self.S[a, b]

    def is_pair(self, a, b):
        return a != b and BASE_SYN[a, b] > 0

    def observe(self, a, b, t):
        s = self.S[a, b]
        s += SYN_LR * (SYN_SCALE * np.clip(t, -1, 1) - s) + SYN_REG * (BASE_SYN[a, b] - s)
        s = float(np.clip(s, SYN_MIN, SYN_MAX))
        self.S[a, b] = self.S[b, a] = s
        return s


def plan_party(qs, masks, syn):
    """전수 탐색: Σ Q + Σ 쌍 시너지, 저주는 조합당 1회."""
    n = len(qs)
    best, best_acts = -1e9, None
    opts = [[a for a in range(6) if masks[i][a]] or [-1] for i in range(n)]
    for combo in itertools.product(*opts):
        if sum(1 for a in combo if a == A_CURSE) > 1:
            continue
        sc = sum(qs[i][a] for i, a in enumerate(combo) if a >= 0)
        for i in range(n):
            for j in range(i + 1, n):
                if combo[i] >= 0 and combo[j] >= 0:
                    sc += syn.pair(combo[i], combo[j])
        if sc > best:
            best, best_acts = sc, combo
    return best_acts


# ───────────────────────── 플레이어(유형별 덱·정책) ─────────────────────────
CATS = ['burn', 'frag', 'chain', 'def', 'neutral']
CAT_ELEM = {'burn': 'fire', 'frag': 'earth', 'chain': 'wind', 'def': 'water', 'neutral': None}
ARCHETYPES = {   # 카테고리 비율, 평균 코스트, 저주 회피 성향(속성 고집이 강할수록 낮음)
    '화상형':    dict(p=[.55, .05, .10, .15, .15], cost=1.7, avoid=0.35),
    '파편형':    dict(p=[.05, .55, .10, .15, .15], cost=1.8, avoid=0.5),
    '연속타격형': dict(p=[.10, .05, .55, .15, .15], cost=1.2, avoid=0.5),
    '피버형':    dict(p=[.25, .20, .25, .25, .05], cost=1.3, avoid=0.6),
    '안정형':    dict(p=[.10, .10, .05, .60, .15], cost=2.2, avoid=0.6),
}


class Card:
    __slots__ = ('cat', 'cost', 'dummy')

    def __init__(self, cat, cost, dummy=False):
        self.cat, self.cost, self.dummy = cat, cost, dummy

    @property
    def elem(self):
        return None if self.dummy else CAT_ELEM[self.cat]


def make_deck(arch, rng, size=20):
    a = ARCHETYPES[arch]
    cats = rng.choice(len(CATS), size=size, p=a['p'])
    cost_p = {1.2: [.75, .2, .05], 1.3: [.7, .25, .05], 1.7: [.45, .4, .15], 1.8: [.4, .4, .2], 2.2: [.2, .4, .4]}[a['cost']]
    costs = rng.choice([1, 2, 3], size=size, p=cost_p)
    return [Card(CATS[c], int(k)) for c, k in zip(cats, costs)]


# ───────────────────────── 적 ─────────────────────────
class Enemy:
    def __init__(self, idx, hp, gmax, atk):
        self.idx, self.maxhp, self.hp = idx, float(hp), float(hp)
        self.gmax, self.dstep = gmax, max(1, gmax // 2)
        self.g, self.mid_done = 0, False
        self.atk, self.atk_i = atk, 0
        self.buffed = False
        self.burn = 0
        self.recover_cd = 0
        self.last = -1

    @property
    def alive(self):
        return self.hp > 0

    def ratio(self):
        return self.hp / self.maxhp


# ───────────────────────── 전투 ─────────────────────────
class Battle:
    def __init__(self, arch, n_enemies, learner, syn, rng, coord=True, logger=None, eps=EPSILON):
        self.arch, self.rng, self.L, self.syn = arch, rng, learner, syn
        self.coord, self.log, self.eps = coord, logger, eps
        self.php_max, self.php = 70.0, 70.0
        self.block = 0.0
        if n_enemies == 1:
            self.enemies = [Enemy(0, 320, 20, [13, 16, 19])]
        else:
            self.enemies = [Enemy(i, 105, g, [7, 8, 10]) for i, g in enumerate([16, 20, 24][:n_enemies])]
        self.deck = make_deck(arch, rng)
        rng.shuffle(self.deck)
        self.draw_pile, self.discard, self.hand = list(self.deck), [], []
        self.draw(5)
        self.awaken_in, self.awaken_left, self.awaken_count = 0, 0, 0
        self.curses = {}               # elem -> uses left
        self.recent = []               # (cat, cost) 최근 사용
        self.cards_played, self.non_awaken_uses = 0, 0
        self.tracks = []               # 지연형 추적
        self.td = []                   # TD 전이
        self.effects = []              # 파티 잔여 효과
        self.combos = []               # 협공 추적
        self.stats = dict(decisions=0, reward_sum=0.0, rewards=0, curse_hits=0, attacks_taken=0,
                          combos=0, team_reward_sum=0.0, coordinated=0, linger=0,
                          acts=np.zeros(6), awakens=0, dmg_taken=0.0)

    # ── 덱 ──
    def draw(self, n):
        for _ in range(n):
            if len(self.hand) >= 5:
                return
            if not self.draw_pile:
                if not self.discard:
                    return
                self.draw_pile = self.discard
                self.discard = []
                self.rng.shuffle(self.draw_pile)
            c = self.draw_pile.pop()
            self.hand.append(c)
            if c.dummy:
                for t in list(self.tracks):
                    if t['a'] == A_EXHAUST and t['card'] is c:
                        self.resolve_track(t, 0.7)
                for fx in self.effects:
                    if fx['a'] == A_EXHAUST and fx.get('card') is c:
                        fx['drawn'] = True

    # ── 입력 ──
    def features(self):
        if not self.recent:
            return np.array([0, 0, 0, 0, .5, 0], float)
        cats = [c for c, _ in self.recent]
        n = len(cats)
        f = [cats.count('burn') / n, cats.count('frag') / n, cats.count('chain') / n, cats.count('def') / n]
        avg = np.mean([k for _, k in self.recent])
        f5 = np.clip((3 - avg) / 2, 0, 1)
        f7 = min(1.0, self.awaken_count / (self.non_awaken_uses / 15.0)) if self.non_awaken_uses > 0 else 0.0
        return np.array(f + [f5, f7], float)

    def context(self, e):
        h = self.hand
        n = len(h)
        cnt = [0] * 5
        for c in h:
            cnt[4 if c.dummy else CATS.index(c.cat)] += 1
        inv = 1.0 / n if n else 0.0
        return np.array([e.ratio(), self.php / self.php_max] + [x * inv for x in cnt] + [min(n / 10, 1)], float)

    def alive(self):
        return [e for e in self.enemies if e.alive]

    def target(self):
        al = self.alive()
        return min(al, key=lambda e: e.hp) if al else None

    def team(self, e):
        p = np.zeros(T)
        allies = [o for o in self.alive() if o is not e]
        if not allies:
            return p
        p[0] = min(len(allies) / 2, 1)
        p[1] = max(1 - o.ratio() for o in allies)
        p[2] = 1.0 if self.target() is e else 0.0
        p[3] = 1.0 if any(o.g / o.gmax >= IMMINENT for o in allies) else 0.0
        p[4] = 1.0 if any(o.buffed for o in allies) else 0.0
        return p

    def enhance_target(self, e):
        cands = [o for o in self.alive() if not o.buffed]
        if not cands:
            return None
        return max(cands, key=lambda o: (o.g / o.gmax, o is e))

    def recover_target(self, e):
        return min(self.alive(), key=lambda o: o.ratio())

    def curse_elem(self):
        el = [c.elem for c in self.hand if c.elem]
        if not el:
            return 'fire'
        return max(sorted(set(el)), key=el.count)  # 동률은 이름순(프로세스마다 set 순서가 달라 결과가 바뀌는 것 방지)

    def mask(self, e):
        m = [True] * 6
        if self.curses:
            m[A_CURSE] = False
        if self.awaken_in <= 0:
            m[A_ABSORB] = False
        if self.enhance_target(e) is None:
            m[A_ENHANCE] = False
        if e.recover_cd > 0:
            m[A_RECOVER] = False
        if len(self.hand) < 2:
            m[A_DISCARD] = False
        if 0 <= e.last < 6:
            m[e.last] = False
        if not any(m):
            m = [True] * 6
            if 0 <= e.last < 6:
                m[e.last] = False
        return m

    def bias(self, e):
        if not self.coord:
            return None
        self.prune_effects()
        b, any_fx = np.zeros(6), False
        for fx in self.effects:
            if fx['src'] is e:
                continue
            any_fx = True
            for a in range(6):
                b[a] += self.syn.pair(a, fx['a'])
        return b if any_fx else None

    # ── 결정 ──
    def evaluate(self, e):
        x = self.features()
        mu = membership(x, self.L.base)
        c = self.context(e)
        p = self.team(e)
        q = self.L.q(mu, c, p)
        return x, mu, c, p, q, self.mask(e)

    def decide(self, e, planned=None):
        x, mu, c, p, q, m = self.evaluate(e)
        bias = self.bias(e)
        explored = False
        if self.rng.rand() < self.eps:
            a = int(self.rng.choice([i for i in range(6) if m[i]]))
            explored = True
        else:
            v = q + (bias if bias is not None else 0)
            a = int(max((i for i in range(6) if m[i]), key=lambda i: v[i]))
        coordinated = False
        if planned is not None and not explored and planned >= 0 and m[planned]:
            coordinated = True
            a = planned
        if bias is not None and not coordinated and bias[a] > 0:
            self.stats['linger'] += 1
        if coordinated:
            self.stats['coordinated'] += 1
        dec = dict(e=e, x=x, mu=mu, c=c, p=p, a=a, hand=len(self.hand), explored=explored, id=0)
        if self.log is not None:
            dec['id'] = self.log.decision(dec, coordinated, e.recover_cd <= 0)
        # TD: 같은 몬스터의 이전 전이에 s' 연결
        for tr in self.td:
            if tr['e'] is e and tr['next'] is None:
                tr['next'] = (mu, c, p)
                tr['next_id'] = dec['id']
        self.td.append(dict(e=e, mu=mu, c=c, p=p, a=a, r=None, next=None, id=dec['id'], next_id=-1, kind=''))
        self.flush_td()
        return dec

    def set_reward(self, dec, r, immediate):
        r = float(np.clip(r, -1, 1))
        self.stats['reward_sum'] += r
        self.stats['rewards'] += 1
        for tr in self.td:
            if tr['id'] == dec['id'] and tr['mu'] is dec['mu'] and tr['r'] is None:
                tr['r'], tr['kind'] = r, ('immediate' if immediate else 'delayed')
                break
        self.flush_td()

    def flush_td(self, final=False):
        keep = []
        for tr in self.td:
            gone = not tr['e'].alive
            if tr['r'] is not None and (tr['next'] is not None or gone or final):
                nxt = tr['next'] if tr['next'] is not None else None
                self.L.observe_td(tr['mu'], tr['c'], tr['p'], tr['a'], tr['r'], nxt)
                if self.log is not None:
                    self.log.reward(tr['id'], tr['a'], tr['r'], tr['kind'],
                                    tr['next_id'] if nxt is not None else -1, nxt is None)
            elif not final:
                keep.append(tr)
        self.td = keep

    # ── 방해행동 실행 ──
    def run_disruption(self, e, planned=None):
        dec = self.decide(e, planned)
        a = dec['a']
        self.stats['decisions'] += 1
        self.stats['acts'][a] += 1
        # 같은 몬스터의 미발현 지연형은 마감
        for t in list(self.tracks):
            if t['e'] is e:
                self.resolve_unfired(t)
        if a != A_RECOVER and e.recover_cd > 0:
            e.recover_cd -= 1
        e.last = a
        fx = dict(a=a, src=e, at=self.cards_played)
        if a == A_CURSE:
            el = self.curse_elem()
            self.curses[el] = CURSE_USES
            self.tracks.append(dict(a=a, e=e, dec=dec, elem=el, hits=0, at=self.cards_played))
            fx['elem'] = el
        elif a == A_EXHAUST:
            card = Card('neutral', 1, dummy=True)
            self.discard.append(card)
            self.tracks.append(dict(a=a, e=e, dec=dec, card=card, at=self.cards_played))
            fx['card'], fx['drawn'] = card, False
        elif a == A_ABSORB:
            before = self.awaken_in
            self.awaken_in = max(0, self.awaken_in - ABSORB_AMOUNT)
            self.set_reward(dec, min(1, before / AWAKEN_INPUT) * 2 - 0.6, True)
        elif a == A_ENHANCE:
            tgt = self.enhance_target(e)
            tgt.buffed = True
            self.tracks.append(dict(a=a, e=e, dec=dec, tgt=tgt, at=self.cards_played))
            fx['tgt'] = tgt
        elif a == A_RECOVER:
            tgt = self.recover_target(e)
            before = tgt.ratio()
            tgt.hp = min(tgt.maxhp, tgt.hp + tgt.maxhp * RECOVER_RATIO)
            e.recover_cd = 2
            self.set_reward(dec, (1 - before) * 2 - 1, True)
            fx['heal'] = tgt
        elif a == A_DISCARD:
            before = len(self.hand)
            if self.hand:
                self.discard.append(self.hand.pop(self.rng.randint(len(self.hand))))
            self.set_reward(dec, min(1, before / 5) * 2 - 0.8, True)
        if self.coord:
            self.effects.append(fx)
            self.begin_combo(fx)

    def resolve_track(self, t, r):
        if t in self.tracks:
            self.tracks.remove(t)
            self.set_reward(t['dec'], r, False)

    def resolve_unfired(self, t):
        if t['a'] == A_CURSE:
            self.resolve_track(t, 0.2 if t['hits'] <= 0 else 0.3 + 0.45 * t['hits'])
        else:
            self.resolve_track(t, -0.3)

    # ── 파티 잔여 효과·협공 ──
    def effect_alive(self, fx):
        age = self.cards_played - fx['at']
        a = fx['a']
        if a == A_CURSE:
            return fx['elem'] in self.curses
        if a == A_EXHAUST:
            return not fx['drawn'] and age < EXHAUST_LINGER
        if a == A_ENHANCE:
            return fx['tgt'].alive and fx['tgt'].buffed
        return age < LINGER[a]

    def prune_effects(self):
        self.effects = [fx for fx in self.effects if self.effect_alive(fx)]

    def begin_combo(self, mine):
        self.prune_effects()
        best, partner = 0, None
        for fx in self.effects:
            if fx['src'] is mine['src'] or not self.syn.is_pair(mine['a'], fx['a']):
                continue
            s = self.syn.pair(mine['a'], fx['a'])
            if partner is None or s > best:
                best, partner = s, fx
        if partner is None:
            return
        pair = {mine['a'], partner['a']}

        def of(a):
            return mine if mine['a'] == a else (partner if partner['a'] == a else None)
        cb = dict(a=mine['a'], b=partner['a'], pair=pair, hp0=self.php, at=self.cards_played)
        if of(A_ENHANCE):
            cb['tgt'] = of(A_ENHANCE)['tgt']
        if of(A_RECOVER):
            cb['heal'] = of(A_RECOVER)['heal']
        if of(A_CURSE):
            cb['elem'] = of(A_CURSE)['elem']
        self.combos.append(cb)

    def resolve_combo(self, cb, t):
        if cb in self.combos:
            self.combos.remove(cb)
            t = float(np.clip(t, -1, 1))
            before = self.syn.S[cb['a'], cb['b']]
            after = self.syn.observe(cb['a'], cb['b'], t) if self.L.online else before
            self.stats['combos'] += 1
            self.stats['team_reward_sum'] += t
            if self.log is not None:
                self.log.synergy(cb['a'], cb['b'], t, before, after)

    def lost(self, cb):
        return max(0.0, (cb['hp0'] - self.php) / self.php_max)

    # ── 플레이어 차례 ──
    def player_turn(self):
        tgt = self.target()
        if tgt is None:
            return
        playable = list(self.hand)
        if not playable:
            self.draw(1)
            self.add_gauge(1)
            return
        avoid = ARCHETYPES[self.arch]['avoid']

        pref = {'화상형': 'burn', '파편형': 'frag', '연속타격형': 'chain', '피버형': None, '안정형': 'def'}[self.arch]

        def score(c):
            if c.dummy:
                return 0.5
            s = {'burn': 3, 'frag': 2.5, 'chain': 3, 'def': 2, 'neutral': 2}[c.cat] + 0.5 * c.cost
            if pref is None:
                s += 1.5 if c.elem else 0          # 피버형: 각성 게이지를 채우는 속성 카드 선호
            elif c.cat == pref:
                s += 1.5
            if c.elem in self.curses and self.php > CURSE_DMG + 5:
                s -= 4 * avoid + 1
            return s
        card = max(playable, key=score)
        self.hand.remove(card)
        self.play(card, tgt)
        self.draw(1)

    def play(self, card, tgt):
        mult = 2.0 if self.awaken_left > 0 else 1.0
        if not card.dummy:
            dmg = {'burn': 3, 'frag': 3, 'chain': 4, 'def': 1, 'neutral': 3}[card.cat] * card.cost * mult
            tgt.hp -= dmg
            if card.cat == 'burn':
                tgt.burn += 2 * card.cost
            if card.cat == 'def':
                self.block += 5 * card.cost
            if card.cat == 'frag' and self.rng.rand() < 0.3:
                self.draw(1)
            # 저주
            if card.elem in self.curses:
                self.php -= CURSE_DMG
                self.stats['curse_hits'] += 1
                for t in self.tracks:
                    if t['a'] == A_CURSE and t['elem'] == card.elem:
                        t['hits'] += 1
                for cb in list(self.combos):
                    if cb['pair'] == {A_CURSE, A_DISCARD} and cb.get('elem') == card.elem:
                        self.resolve_combo(cb, 0.8)
                self.curses[card.elem] -= 1
                if self.curses[card.elem] <= 0:
                    del self.curses[card.elem]
                    for t in list(self.tracks):
                        if t['a'] == A_CURSE and t['elem'] == card.elem:
                            self.resolve_unfired(t)
                    for cb in list(self.combos):
                        if cb['pair'] == {A_CURSE, A_DISCARD} and cb.get('elem') == card.elem:
                            self.resolve_combo(cb, -0.4)
            self.recent.append((card.cat, card.cost))
            self.recent = self.recent[-PROFILE_WINDOW:]
        self.discard.append(card)
        self.cards_played += 1
        for cb in list(self.combos):
            if cb['pair'] == {A_ABSORB, A_EXHAUST} and self.cards_played - cb['at'] >= COMBO_AWAKEN_WINDOW:
                self.resolve_combo(cb, 0.6)
        if self.awaken_left > 0:
            self.awaken_left -= 1
        else:
            self.non_awaken_uses += 1
            self.add_gauge(card.cost)
            if card.elem:
                self.awaken_in += 1
                if self.awaken_in >= AWAKEN_INPUT and self.alive():
                    self.awaken_in = 0
                    self.awaken_left = AWAKEN_CARDS
                    self.awaken_count += 1
                    self.stats['awakens'] += 1
                    for cb in list(self.combos):
                        if cb['pair'] == {A_ABSORB, A_EXHAUST}:
                            self.resolve_combo(cb, -0.6)
        self.tick()

    def tick(self):
        for t in list(self.tracks):
            if self.cards_played - t['at'] >= TRACK_TIMEOUT_CARDS:
                self.resolve_unfired(t)
            elif t['a'] == A_ENHANCE and not t['tgt'].alive:
                self.resolve_unfired(t)
        for cb in list(self.combos):
            if 'tgt' in cb and not cb['tgt'].alive:
                self.resolve_combo(cb, -0.5)
            elif self.cards_played - cb['at'] >= COMBO_TIMEOUT_CARDS:
                self.resolve_combo(cb, -0.3)

    # ── 적 게이지·행동 ──
    def add_gauge(self, amount):
        if self.awaken_left > 0:
            return
        queue = []
        for _ in range(amount):
            for e in self.alive():
                e.g += 1
                if e.g == e.dstep and not e.mid_done:
                    e.mid_done = True
                    queue.append(('d', e))
                if e.g >= e.gmax:
                    e.g, e.mid_done = 0, False
                    queue.append(('a', e))
        # 같은 타이밍 방해행동 → 파티 조율
        dis = [e for k, e in queue if k == 'd']
        plan = {}
        if self.coord and len(dis) >= 2:
            qs, ms = [], []
            for e in dis[:4]:
                _, _, _, _, q, m = self.evaluate(e)
                b = self.bias(e)
                qs.append(q + (b if b is not None else 0))
                ms.append(m)
            acts = plan_party(qs, ms, self.syn)
            plan = {id(e): a for e, a in zip(dis[:4], acts)}
        for k, e in queue:
            if not e.alive or self.php <= 0:
                continue
            if k == 'd':
                self.run_disruption(e, plan.get(id(e)))
            else:
                self.enemy_attack(e)

    def enemy_attack(self, e):
        if e.burn > 0:
            e.hp -= e.burn
            e.burn = max(0, e.burn - 2)
            if not e.alive:
                return
        dmg = e.atk[e.atk_i % len(e.atk)]
        e.atk_i += 1
        if e.buffed:
            dmg = int(np.ceil(dmg * 1.5))
            e.buffed = False
            hp_before = self.php
            hit = max(0.0, dmg - self.block)
            self.block = max(0.0, self.block - dmg)
            self.php -= hit
            lost = (hp_before - self.php) / self.php_max
            for t in list(self.tracks):
                if t['a'] == A_ENHANCE and t['tgt'] is e:
                    self.resolve_track(t, 0.4 + lost * 3)
            for cb in list(self.combos):
                if cb.get('tgt') is e:
                    if cb['pair'] == {A_ENHANCE, A_DISCARD}:
                        self.resolve_combo(cb, self.lost(cb) * 5 - 0.25)
                    elif cb['pair'] == {A_RECOVER, A_ENHANCE}:
                        alive = cb.get('heal') is not None and cb['heal'].alive
                        self.resolve_combo(cb, (0.3 if alive else -0.5) + self.lost(cb) * 3)
        else:
            hit = max(0.0, dmg - self.block)
            self.block = max(0.0, self.block - dmg)
            self.php -= hit
        self.stats['attacks_taken'] += 1
        self.awaken_in = max(0, self.awaken_in - ATTACK_AWAKEN_DRAIN)

    # ── 진행 ──
    def run(self, max_cards=200):
        hp0 = self.php
        while self.php > 0 and self.alive() and self.cards_played < max_cards:
            self.player_turn()
        # 종료: 미발현 지연형은 마감, 협공은 버림, TD는 터미널
        for t in list(self.tracks):
            self.resolve_unfired(t)
        self.combos.clear()
        self.flush_td(final=True)
        st = self.stats
        st['win'] = self.php > 0 and not self.alive()
        st['hp_lost'] = max(0.0, hp0 - max(self.php, 0)) / self.php_max
        st['cards'] = self.cards_played
        return st


# ───────────────────────── 로거(DisruptionLogger 형식) ─────────────────────────
class Logger:
    HEADER = ("f1,f2,f3,f4,f5,f7,enemy_hp,player_hp,hand_fire,hand_frag,hand_chain,hand_def,hand_null,hand_count,"
              "recover_ready,action,decision_id,monster,team_allies,team_ally_weak,team_targeted,team_ally_imminent,"
              "team_ally_buffed,explored,coordinated,player_type")

    def __init__(self, out_dir, run_name):
        os.makedirs(os.path.join(out_dir, 'rewards'), exist_ok=True)
        self.dec = open(os.path.join(out_dir, f'{run_name}.csv'), 'w', newline='', encoding='utf-8')
        self.rew = open(os.path.join(out_dir, 'rewards', f'{run_name}_rewards.csv'), 'w', newline='', encoding='utf-8')
        self.syn = open(os.path.join(out_dir, 'rewards', f'{run_name}_synergy.csv'), 'w', newline='', encoding='utf-8')
        self.dec.write(self.HEADER + '\n')
        self.rew.write('decision_id,action,reward,kind,next_decision_id,terminal\n')
        self.syn.write('action_a,action_b,team_reward,synergy_before,synergy_after\n')
        self.next_id = 0
        self.ptype = ''

    def decision(self, d, coordinated, recover_ready):
        self.next_id += 1
        x, c, p = d['x'], d['c'], d['p']
        vals = [*x, *c[:7]]
        row = ','.join(f'{v:.4f}' for v in vals)
        row += f",{d['hand']},{int(recover_ready)},{ACTIONS[d['a']]},{self.next_id},enemy{d['e'].idx},"
        row += ','.join(f'{v:.4f}' for v in p)
        row += f",{int(d['explored'])},{int(coordinated)},{self.ptype}\n"
        self.dec.write(row)
        return self.next_id

    def reward(self, did, a, r, kind, nid, terminal):
        if did > 0:
            self.rew.write(f'{did},{ACTIONS[a]},{r:.4f},{kind},{nid if nid > 0 else -1},{int(terminal)}\n')

    def synergy(self, a, b, t, before, after):
        self.syn.write(f'{ACTIONS[a]},{ACTIONS[b]},{t:.4f},{before:.4f},{after:.4f}\n')

    def close(self):
        for f in (self.dec, self.rew, self.syn):
            f.close()
