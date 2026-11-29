# 적 AI 시뮬레이터 (ai_sim)

게임의 적 AI 판단·학습 코드를 Python으로 옮긴 전투 시뮬레이터입니다. 보고서의 "시뮬레이션 실험" 절 결과는 여기서 나왔습니다.

- `aisim.py`: 시뮬레이터 본체입니다.
  - 게임 코드와 같게 옮긴 부분: FCM, Q 합성, 가용성 마스크, 효과 추적 보상, 온라인 학습(TD), 파티 조율, 시너지 학습. 가중치는 `Assets/_Project/Scripts/Battle/AI/EnemyAiModel.cs`에서 직접 읽습니다.
  - 단순화한 부분: 카드 효과, 플레이어 정책, 시간(카드 1장 = 2초로 환산).
- `run_all.py`: 아래 네 단계를 차례로 실행합니다.
  1. 데이터 생성: `data/ai_logs/`에 DisruptionLogger와 같은 형식의 CSV를 만듭니다.
  2. 효과 추적 보상으로 오프라인 재학습(FQI)
  3. 실험 1: 기존 베이스와 재학습 베이스 비교
  4. 실험 2: 단일 전투, 합동(조율 끔), 합동(조율 켬) 비교
- `results/results.json`: 실험 결과
- `results/retrained_weights.npz`: 재학습한 가중치. 게임에는 적용하지 않았습니다.

실행 방법:

```
python run_all.py
```

numpy만 있으면 됩니다. 시드가 고정돼 있어 다시 돌리면 같은 결과가 나옵니다.
