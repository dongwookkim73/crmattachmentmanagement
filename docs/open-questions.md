# 확인이 필요한 항목 (GUESS)

실제 Dataverse에서 PoC로 확인해야 하는 가정들입니다.

1. **본문을 null로 업데이트했을 때 동작.** 파일 이름과 MIME 형식이 남고 filesize가 0이 되는지, 노트가 계속 "첨부 있음"으로 보이는지.
2. **보낸 이메일 첨부 업데이트 가능 여부.** 거부되면 파일은 Blob과 참조에 저장되고 본문은 Dataverse에 그대로 남습니다 (`OffloadedBodyNotCleared`). 이 경우 용량 절감이 없습니다.
3. **이메일 전달/회신.** 본문이 비워진 첨부가 있는 이메일을 전달하면 새 첨부도 비어 있을 수 있습니다. 필요하면 activitymimeattachment Create 시 Blob에서 본문을 채워 넣는 동기 플러그인을 추가합니다.
4. **기본 UI 다운로드.** 모델 기반 앱의 첨부 다운로드가 Retrieve를 쓰는지. 쓰면 `RehydrateOnRetrievePlugin`으로 기존 버튼을 그대로 쓸 수 있고, 아니면 사용자에게는 별도 "다운로드" 버튼이 필요합니다.
5. **공유 첨부.** 여러 이메일이 같은 attachment 본문을 공유하는 경우(activitymimeattachment.attachmentid) 한 쪽을 비우면 다른 쪽도 비는지.
6. **Storage 역할.** index tag 작업에 Data Owner가 꼭 필요한지.
7. **처리 속도.** 기존 8만 개 이동 속도 (파일당 1~3초 가정).
8. **.NET 10 Flex Consumption.** 대상 지역에서 .NET 10 isolated를 지원하는지. 안 되면 TargetFramework만 net8.0으로 바꾸면 됩니다 (.NET 8 지원은 2026-11에 끝났으니 가능하면 10 사용).

## 아직 결정되지 않은 것

- 압축 전 원본 보관 여부와 계층 (`KeepOriginal`, `OriginalAccessTier`). 현재 기본값: 보관 안 함.
- 이동 대상 최소 크기 (`MinFileSizeBytes`). 현재 기본값: 0 (모두 이동).
