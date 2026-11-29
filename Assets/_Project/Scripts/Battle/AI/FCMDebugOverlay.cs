using UnityEngine;
using UnityEngine.UI;
using TMPro;
using System.Collections;
using Battle.AI;

// FCM-RBFN 적 AI 실시간 디버그 오버레이 (특성·소속도·Q값·결정·보상 표시)
public class FCMDebugOverlay : MonoBehaviour
{
    [Header("표시 설정")]
    [SerializeField] private KeyCode toggleKey = KeyCode.F2;        // 표시 토글 키
    [SerializeField] private float displayDuration = 6f;            // 자동 숨김까지 시간
    [SerializeField] private bool alwaysVisible = true;            // 상시 표시 여부
    [Tooltip("끄면 디버그 창을 화면에 절대 표시하지 않음(자동 팝업·상시표시·F2 토글 모두 무시). 디버깅할 때만 켜기.")]
    [SerializeField] private bool overlayEnabled = false;          // 오버레이 전체 on/off
    [Header("폰트")]
    [SerializeField] private TMP_FontAsset koreanFont;             // 한글 폰트 에셋
    [Tooltip("전체 글자/패널 배율 — 화면에서 작게 보이면 인스펙터에서 키우세요(예: 1.6, 2.0). 게임뷰 창이 작을수록 크게.")]
    [SerializeField] private float uiScale = 1.4f;                 // UI 배율

    private Canvas canvas;            // 오버레이 캔버스
    private GameObject panel;         // 패널 루트
    private bool isVisible = false;   // 현재 표시 상태
    private TMP_FontAsset _font;      // 실제 사용 폰트

    private Image[] featureBars = new Image[6];        // 특성 바
    private TMP_Text[] featureLabels = new TMP_Text[6]; // 특성 라벨
    private Image[] memberBars = new Image[5];          // 소속도 바
    private TMP_Text[] memberLabels = new TMP_Text[5];  // 소속도 라벨
    private Image[] qBars = new Image[6];               // Q값 바
    private TMP_Text[] qLabels = new TMP_Text[6];       // Q값 라벨
    private TMP_Text contextLabel1, contextLabel2, resultText, rewardText; // 컨텍스트/결과/보상 텍스트
    private TMP_Text teamLabel1, teamLabel2;                 // 팀 입력 p[5]
    private TMP_Text partyHeaderText, partyAssignText, synergyText; // 파티 조율·시너지 학습
    private Image resultBg;            // 결과 배경
    private Coroutine hideCoroutine;   // 자동 숨김 코루틴

    private int _seenDec = -1, _seenRew = -1;   // 마지막으로 그린 결정/보상 버전
    private int _seenParty = -1, _seenSyn = -1; // 마지막으로 그린 조율/시너지 버전

    static readonly Color GREY = new Color(0.6f, 0.6f, 0.6f);          // 보조 텍스트 색
    static readonly Color DIM = new Color(0.4f, 0.4f, 0.45f, 0.7f);    // 제외 항목 색
    static readonly Color[] FC = { new Color(0.92f, 0.40f, 0.40f), new Color(0.82f, 0.56f, 0.30f), new Color(0.30f, 0.70f, 0.50f), new Color(0.38f, 0.62f, 0.92f), new Color(0.95f, 0.80f, 0.30f), new Color(0.68f, 0.54f, 0.88f) }; // 특성 색
    static readonly string[] FN = { "f1 화상사용", "f2 파편사용", "f3 연쇄사용", "f4 방어사용", "f5 저코스트", "f7 각성활용" };   // 특성 이름
    static readonly Color[] TC = { new Color(0.92f, 0.40f, 0.40f), new Color(0.82f, 0.56f, 0.30f), new Color(0.20f, 0.70f, 0.62f), new Color(0.95f, 0.80f, 0.30f), new Color(0.40f, 0.62f, 0.92f) }; // 유형 색
    static readonly string[] TN = { "화상형", "파편형", "연속타격형", "피버형", "안정형" };   // 유형 이름
    static readonly Color[] AC = { new Color(0.70f, 0.48f, 0.90f), new Color(0.58f, 0.62f, 0.72f), new Color(0.30f, 0.78f, 0.86f), new Color(0.92f, 0.40f, 0.36f), new Color(0.36f, 0.78f, 0.50f), new Color(0.95f, 0.66f, 0.26f) }; // 방해행동 색
    static readonly string[] AN = { "저주", "탈진", "흡수", "강화", "회복", "버리기" };   // 방해행동 이름

    // 초기화: UI 구성 및 버전 동기화
    void Start()
    {
        BuildUI();
        _seenDec = AiDebug.DecisionVersion;
        _seenRew = AiDebug.RewardVersion;
        _seenParty = AiDebug.PartyVersion;
        _seenSyn = AiDebug.SynergyVersion;
        SetVisible(overlayEnabled && alwaysVisible);
        if (overlayEnabled && alwaysVisible) Refresh();
    }

    // 매 프레임 토글 입력·새 결정/보상 감지 처리
    void Update()
    {
        if (!overlayEnabled)
        {
            if (isVisible) SetVisible(false);
            return;
        }

        if (Input.GetKeyDown(toggleKey))
        {
            if (isVisible) SetVisible(false);
            else { SetVisible(true); Refresh(); if (!alwaysVisible) RestartHide(); }
        }

        bool changed = AiDebug.DecisionVersion != _seenDec || AiDebug.RewardVersion != _seenRew
                    || AiDebug.PartyVersion != _seenParty || AiDebug.SynergyVersion != _seenSyn;
        if (changed)
        {
            _seenDec = AiDebug.DecisionVersion;
            _seenRew = AiDebug.RewardVersion;
            _seenParty = AiDebug.PartyVersion;
            _seenSyn = AiDebug.SynergyVersion;
            if (!alwaysVisible && !isVisible) SetVisible(true);
            if (isVisible || alwaysVisible) Refresh();
            if (!alwaysVisible && isVisible) RestartHide();
        }
    }

    // 자동 숨김 타이머 재시작
    void RestartHide()
    {
        if (hideCoroutine != null) StopCoroutine(hideCoroutine);
        hideCoroutine = StartCoroutine(HideAfter());
    }
    // 지정 시간 후 패널 숨김
    IEnumerator HideAfter() { yield return new WaitForSeconds(displayDuration); SetVisible(false); }
    // 패널 표시 상태 설정
    void SetVisible(bool v) { isVisible = v; if (panel != null) panel.SetActive(v); }

    // 최신 결정/보상으로 패널 내용 갱신
    void Refresh()
    {
        RefreshParty();
        if (!AiDebug.HasDecision)
        {
            teamLabel1.text = "-";
            teamLabel2.text = "";
            for (int i = 0; i < 6; i++) { featureBars[i].fillAmount = 0; featureLabels[i].text = $"{FN[i]}  -"; }
            for (int i = 0; i < 5; i++) { memberBars[i].fillAmount = 0; memberLabels[i].text = $"  {TN[i]}  -"; }
            for (int i = 0; i < 6; i++) { qBars[i].fillAmount = 0; qLabels[i].text = $"  {AN[i]}  -"; }
            contextLabel1.text = "상황: 대기";
            contextLabel2.text = "";
            resultText.text = "결정 대기...";
            resultText.color = Color.white;
            resultBg.color = new Color(0.2f, 0.2f, 0.25f, 0.25f);
            rewardText.text = "보상 대기...";
            rewardText.color = GREY;
            return;
        }

        var d = AiDebug.LastDecision;

        for (int i = 0; i < 6; i++)
        {
            float v = (d.features != null && i < d.features.Length) ? d.features[i] : 0f;
            featureBars[i].fillAmount = Mathf.Clamp01(v);
            featureBars[i].color = FC[i];
            featureLabels[i].text = $"{FN[i]}  {v:F2}";
        }

        int dom = ArgMax(d.membership);
        for (int i = 0; i < 5; i++)
        {
            float v = (d.membership != null && i < d.membership.Length) ? d.membership[i] : 0f;
            memberBars[i].fillAmount = Mathf.Clamp01(v);
            bool top = (i == dom);
            memberBars[i].color = top ? TC[i] : new Color(TC[i].r, TC[i].g, TC[i].b, 0.35f);
            memberLabels[i].text = $"{(top ? "> " : "  ")}{TN[i]}  {Mathf.RoundToInt(v * 100)}%";
            memberLabels[i].color = top ? TC[i] : GREY;
        }

        if (d.context != null && d.context.Length >= 7)
        {
            contextLabel1.text = $"적HP {d.context[0]:P0}    플HP {d.context[1]:P0}";
            contextLabel2.text = $"손패 {d.handCount}  화{d.context[2]:P0} 파{d.context[3]:P0} 연{d.context[4]:P0} 방{d.context[5]:P0} 무{d.context[6]:P0}";
        }

        bool hasTeam = false;
        if (d.team != null) for (int i = 0; i < d.team.Length; i++) if (Mathf.Abs(d.team[i]) > 1e-4f) { hasTeam = true; break; }
        if (!hasTeam)
        {
            teamLabel1.text = "단일 전투 (p 모두 0)";
            teamLabel2.text = "";
        }
        else
        {
            float P(int i) => i < d.team.Length ? d.team[i] : 0f;
            teamLabel1.text = $"동료 {P(0):F2}   약한 동료 {P(1):F2}   조준됨 {P(2):F0}";
            teamLabel2.text = $"공격 임박 동료 {P(3):F0}   강화된 동료 {P(4):F0}";
        }

        float qmin = float.PositiveInfinity, qmax = float.NegativeInfinity;
        if (d.q != null)
            for (int a = 0; a < d.q.Length; a++) { if (d.q[a] < qmin) qmin = d.q[a]; if (d.q[a] > qmax) qmax = d.q[a]; }
        float span = Mathf.Max(1e-4f, qmax - qmin);
        for (int a = 0; a < 6; a++)
        {
            float q = (d.q != null && a < d.q.Length) ? d.q[a] : 0f;
            bool avail = (d.mask == null) || (a < d.mask.Length && d.mask[a]);
            bool chosen = (a == d.action);
            qBars[a].fillAmount = (d.q != null) ? Mathf.Clamp01((q - qmin) / span) : 0f;
            qBars[a].color = avail ? (chosen ? AC[a] : new Color(AC[a].r, AC[a].g, AC[a].b, 0.55f)) : DIM;
            float sb = (d.bias != null && a < d.bias.Length) ? d.bias[a] : 0f;
            string sTxt = Mathf.Abs(sb) > 1e-4f ? $"  S{sb:+0.00;-0.00}" : "";
            qLabels[a].text = $"{(chosen ? "> " : "  ")}{AN[a]} {q:+0.00;-0.00}{sTxt}{(avail ? "" : " (X)")}";
            qLabels[a].color = avail ? (chosen ? Color.white : new Color(0.8f, 0.8f, 0.82f)) : GREY;
        }

        int ai = Mathf.Clamp(d.action, 0, 5);
        resultText.text = $"선택: {AN[ai]}{(d.explored ? "   (탐험)" : "")}";
        resultText.color = AC[ai];
        resultBg.color = new Color(AC[ai].r, AC[ai].g, AC[ai].b, 0.18f);

        if (AiDebug.RewardVersion > 0 && AiDebug.RewardAction >= 0)
        {
            int ra = Mathf.Clamp(AiDebug.RewardAction, 0, 5);
            string kind = AiDebug.RewardImmediate ? "즉시" : "발현";
            rewardText.text = $"보상: {AN[ra]}  r={AiDebug.Reward:+0.00;-0.00} ({kind})  d={AiDebug.Drift:F3}";
            rewardText.color = AiDebug.Reward >= 0f ? new Color(0.4f, 0.85f, 0.5f) : new Color(0.94f, 0.45f, 0.4f);
        }
        else
        {
            rewardText.text = "보상 대기...";
            rewardText.color = GREY;
        }
    }

    // 파티 조율·시너지 학습 표시 갱신
    void RefreshParty()
    {
        if (AiDebug.PartyVersion > 0)
        {
            partyHeaderText.text = AiDebug.PartyHeader;
            partyAssignText.text = AiDebug.PartyAssign;
            partyHeaderText.color = new Color(0.88f, 0.88f, 0.88f);
        }
        else
        {
            partyHeaderText.text = "조율 대기... (동시에 방해행동할 때)";
            partyAssignText.text = "";
            partyHeaderText.color = GREY;
        }

        if (AiDebug.SynergyVersion > 0)
        {
            synergyText.text = "S 학습: " + AiDebug.SynergyText;
            synergyText.color = new Color(0.95f, 0.80f, 0.30f);
        }
        else
        {
            synergyText.text = "S 학습 대기...";
            synergyText.color = GREY;
        }
    }

    // 배열에서 최댓값 인덱스 반환
    static int ArgMax(float[] v)
    {
        if (v == null || v.Length == 0) return 0;
        int idx = 0; float best = v[0];
        for (int i = 1; i < v.Length; i++) if (v[i] > best) { best = v[i]; idx = i; }
        return idx;
    }

    // 글리프가 충분한 표시용 폰트 해석(부족 시 Resources 폰트로 교체)
    TMP_FontAsset ResolveFont()
    {
        if (koreanFont != null && koreanFont.characterTable != null && koreanFont.characterTable.Count >= 2000)
            return koreanFont;
        var full = Resources.Load<TMP_FontAsset>("SpoqaHanSansNeo-Bold SDF")
                ?? Resources.Load<TMP_FontAsset>("NanumGothic SDF");
        return full != null ? full : koreanFont;
    }

    // 오버레이 UI 전체 구성
    void BuildUI()
    {
        float s = uiScale < 0.5f ? 1.4f : uiScale;
        _font = ResolveFont();
        int F(float px) => Mathf.RoundToInt(px * s);
        Vector2 V(float x, float y) => new Vector2(x * s, y * s);

        var co = new GameObject("FCMDebugCanvas"); co.transform.SetParent(transform);
        canvas = co.AddComponent<Canvas>(); canvas.renderMode = RenderMode.ScreenSpaceOverlay; canvas.sortingOrder = 100;
        co.AddComponent<CanvasScaler>().uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        co.GetComponent<CanvasScaler>().referenceResolution = new Vector2(1920, 1080);
        co.AddComponent<GraphicRaycaster>();

        const float W = 400, LBLW = 208, BARX = 218, BARW = 172, BARH = 11, ROW = 18;
        panel = MP(co.transform, "P", new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), V(16, -16), V(W, 540));
        float y = -8;
        ML(panel.transform, "T", "FCM-RBFN 적 AI 실시간", F(15), FontStyles.Bold, Color.white, V(10, y), V(W - 20, 24), s); y -= 24;

        ML(panel.transform, "FH", "특성 x[6] (플레이 빈도)", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        for (int i = 0; i < 6; i++)
        {
            featureLabels[i] = ML(panel.transform, $"FL{i}", $"{FN[i]}  -", F(11), FontStyles.Normal, FC[i], V(10, y), V(LBLW, ROW), s);
            featureBars[i] = MkBar(panel.transform, $"FB{i}", FC[i], V(BARX, y + 1), V(BARW, BARH), s); y -= ROW;
        }
        y -= 4;

        ML(panel.transform, "MH", "FCM 유형 소속도 [5]", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        for (int i = 0; i < 5; i++)
        {
            memberLabels[i] = ML(panel.transform, $"ML{i}", $"  {TN[i]}  -", F(11), FontStyles.Normal, TC[i], V(10, y), V(LBLW, ROW), s);
            memberBars[i] = MkBar(panel.transform, $"MB{i}", TC[i], V(BARX, y + 1), V(BARW, BARH), s); y -= ROW;
        }
        y -= 4;

        ML(panel.transform, "CH", "상황 (컨텍스트)", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        contextLabel1 = ML(panel.transform, "C1", "상황: 대기", F(11), FontStyles.Normal, new Color(0.88f, 0.88f, 0.88f), V(10, y), V(W - 20, ROW), s); y -= ROW;
        contextLabel2 = ML(panel.transform, "C2", "", F(11), FontStyles.Normal, new Color(0.88f, 0.88f, 0.88f), V(10, y), V(W - 20, ROW), s); y -= ROW;
        y -= 3;

        ML(panel.transform, "PH", "팀 입력 p[5]", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        teamLabel1 = ML(panel.transform, "P1", "-", F(11), FontStyles.Normal, new Color(0.88f, 0.88f, 0.88f), V(10, y), V(W - 20, ROW), s); y -= ROW;
        teamLabel2 = ML(panel.transform, "P2", "", F(11), FontStyles.Normal, new Color(0.88f, 0.88f, 0.88f), V(10, y), V(W - 20, ROW), s); y -= ROW;
        y -= 3;

        ML(panel.transform, "QH", "Q값 / 방해행동 [6]   (> 선택, S 시차 협공 보너스, X 제외)", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        for (int a = 0; a < 6; a++)
        {
            qLabels[a] = ML(panel.transform, $"QL{a}", $"  {AN[a]}  -", F(11), FontStyles.Normal, new Color(0.8f, 0.8f, 0.82f), V(10, y), V(LBLW, ROW), s);
            qBars[a] = MkBar(panel.transform, $"QB{a}", AC[a], V(BARX, y + 1), V(BARW, BARH), s); y -= ROW;
        }
        y -= 6;

        var rb = MP(panel.transform, "RB", new Vector2(0, 1), new Vector2(0, 1), new Vector2(0, 1), V(10, y), V(W - 20, 30));
        resultBg = rb.GetComponent<Image>(); resultBg.color = new Color(0.2f, 0.2f, 0.25f, 0.25f);
        resultText = ML(rb.transform, "RT", "결정 대기...", F(15), FontStyles.Bold, Color.white, V(8, -3), V(W - 36, 26), s); y -= 34;

        rewardText = ML(panel.transform, "RW", "보상 대기...", F(12), FontStyles.Bold, GREY, V(10, y), V(W - 20, 20), s); y -= 24;

        ML(panel.transform, "YH", "파티 조율 / 시너지 학습", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, 18), s); y -= 19;
        partyHeaderText = ML(panel.transform, "Y1", "", F(11), FontStyles.Normal, GREY, V(10, y), V(W - 20, ROW), s); y -= ROW;
        partyAssignText = ML(panel.transform, "Y2", "", F(11), FontStyles.Normal, new Color(0.88f, 0.88f, 0.88f), V(10, y), V(W - 20, ROW * 2), s);
        partyAssignText.textWrappingMode = TextWrappingModes.Normal; y -= ROW * 2;
        synergyText = ML(panel.transform, "Y3", "", F(11), FontStyles.Bold, GREY, V(10, y), V(W - 20, ROW * 2), s);
        synergyText.textWrappingMode = TextWrappingModes.Normal; y -= ROW * 2;
        RefreshParty();
        ML(panel.transform, "HT", $"[{toggleKey}] 토글", F(9), FontStyles.Normal, new Color(0.5f, 0.5f, 0.5f), V(10, y), V(W - 20, 16), s);

        var pr = panel.GetComponent<RectTransform>();
        pr.sizeDelta = new Vector2(W * s, (-y + 14) * s);
        panel.SetActive(alwaysVisible);
    }

    // 패널/배경 GameObject 생성
    GameObject MP(Transform p, string n, Vector2 amin, Vector2 amax, Vector2 piv, Vector2 pos, Vector2 sz) { var o = new GameObject(n); o.transform.SetParent(p, false); var r = o.AddComponent<RectTransform>(); r.anchorMin = amin; r.anchorMax = amax; r.pivot = piv; r.anchoredPosition = pos; r.sizeDelta = sz; o.AddComponent<Image>().color = new Color(0.08f, 0.08f, 0.12f, 0.92f); return o; }
    // 텍스트 라벨 생성
    TMP_Text ML(Transform p, string n, string txt, int sz, FontStyles st, Color c, Vector2 pos, Vector2 size, float scale) { var o = new GameObject(n); o.transform.SetParent(p, false); var r = o.AddComponent<RectTransform>(); r.anchorMin = new Vector2(0, 1); r.anchorMax = new Vector2(0, 1); r.pivot = new Vector2(0, 1); r.anchoredPosition = pos; r.sizeDelta = size; var t = o.AddComponent<TextMeshProUGUI>(); t.text = txt; t.fontSize = sz; t.fontStyle = st; t.color = c; t.raycastTarget = false; t.enableAutoSizing = false; t.overflowMode = TextOverflowModes.Overflow; t.textWrappingMode = TextWrappingModes.NoWrap; if (_font != null) t.font = _font; return t; }
    // 채움 막대 생성
    Image MkBar(Transform p, string n, Color c, Vector2 pos, Vector2 sz, float scale) { var bo = new GameObject(n + "_B"); bo.transform.SetParent(p, false); var br = bo.AddComponent<RectTransform>(); br.anchorMin = new Vector2(0, 1); br.anchorMax = new Vector2(0, 1); br.pivot = new Vector2(0, 1); br.anchoredPosition = pos; br.sizeDelta = sz; bo.AddComponent<Image>().color = new Color(0.2f, 0.2f, 0.25f, 0.8f); var fo = new GameObject(n + "_F"); fo.transform.SetParent(bo.transform, false); var fr = fo.AddComponent<RectTransform>(); fr.anchorMin = Vector2.zero; fr.anchorMax = Vector2.one; fr.sizeDelta = Vector2.zero; fr.anchoredPosition = Vector2.zero; var fi = fo.AddComponent<Image>(); fi.color = c; fi.type = Image.Type.Filled; fi.fillMethod = Image.FillMethod.Horizontal; fi.fillOrigin = 0; fi.fillAmount = 0; return fi; }
}
