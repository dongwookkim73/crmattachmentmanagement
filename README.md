# CRM Attachment Storage

지원이 끝난 Microsoft Labs **Attachment Management** 애드온을 대체하는 C# 구현입니다.
Dynamics 365 / Dataverse의 노트 첨부(annotation)와 이메일 첨부(activitymimeattachment) 파일을
Azure Blob Storage로 옮기고, Dataverse에는 파일 이름과 참조만 남깁니다.

> 1차 버전입니다. 실제 환경에서 확인하지 못한 부분은 코드와 문서에 **GUESS** 로 표시했습니다.

## 기능

| 원래 애드온 | 이 구현 |
|---|---|
| 새 첨부를 Blob으로 이동 | Dataverse webhook → Azure Function(큐) → Blob 업로드, 참조 저장, Dataverse 본문 비우기 |
| "Move to Blob" 버튼 (클릭당 140개) | `ams-migrate migrate` CLI (개수 제한 없음, 중단 후 재실행 안전) + 매일 밤 자동 sweep |
| 레코드 삭제 시 Blob 삭제 | Delete webhook → 정책에 따라 삭제 / 보존 / 삭제 태그 |
| SAS로 다운로드 | Custom API `ams_GetAttachmentUrl` (사용자 권한으로 레코드 확인) → 5분짜리 읽기 전용 user delegation SAS |
| (없음) | 2MB 넘는 이미지 약 80% 압축 (SkiaSharp), 원본 보관 여부 설정 가능 |
| (없음) | **다른 environment로 옮긴 레코드가 같은 스토리지를 참조** (`StorageAlias` + `relink`) |

## 구성

```
src/AttachmentStorage.Core        공통 로직 (Dataverse, Blob, 압축, 이동/삭제/다운로드/relink)
src/AttachmentStorage.Functions   Azure Functions (.NET 10 isolated): webhook, 큐 처리, 다운로드, 야간 sweep
src/AttachmentStorage.Migration   ams-migrate CLI: 기존 파일 일괄 이동, relink, 복원, 태그된 blob 정리
src/AttachmentStorage.Plugins     Dataverse 플러그인 (.NET Framework 4.6.2): 다운로드 Custom API, (선택) Retrieve 시 복원
webresources/ams_download.js      명령 버튼용 JavaScript
tests/AttachmentStorage.Tests     단위 테스트 (xUnit)
docs/                             설치와 운영 문서
```

```
사용자 ─ 첨부 업로드 ─▶ Dataverse ─(비동기 webhook)─▶ Function: DataverseWebhook ─▶ Storage Queue
                                                                                       │
                       Dataverse ◀─ 참조 저장, 본문 비우기 ─ Function: ProcessAttachment ◀┘
                                                              │ 압축 후 업로드
                                                              ▼
                                                         Azure Blob (managed identity)
사용자 ─ 다운로드 버튼 ─▶ Custom API ams_GetAttachmentUrl (플러그인, 사용자 권한 확인)
                          └▶ Function: GetDownloadUrl ─▶ 5분 SAS URL ─▶ 브라우저가 Blob에서 직접 받음
```

- Dataverse 연결: `Microsoft.PowerPlatform.Dataverse.Client` (`ServiceClient`, managed identity 토큰). `CrmServiceClient`는 쓰지 않습니다.
- Blob 연결: managed identity (계정 키나 저장된 SAS 없음).
- 노트(annotation)에는 사용자 지정 열을 추가할 수 없어서, 참조는 별도 테이블 `ams_attachmentreference`에 저장합니다.

## 다른 environment에서 같은 스토리지 참조하기

Dataverse에는 스토리지 계정 URL이 아니라 **논리 이름(`StorageAlias`, 예: `primary`)과 blob 경로**만 저장합니다.
Blob 경로에도 environment 정보가 없습니다 (`annotation/2026/12/<레코드ID>/<파일명>`).
그래서 새 environment 설정에서 같은 alias를 같은 스토리지 계정에 연결하면 옮겨 온 레코드가 그대로 같은 파일을 가리킵니다.

```jsonc
"StorageAccounts": { "primary": { "BlobServiceUri": "https://contosoattach.blob.core.windows.net" } },
"Environments": {
  "prod": { "OrganizationId": "...", "Url": "https://contoso.crm5.dynamics.com",     "StorageAlias": "primary", "DeletePolicy": "DeleteIfOwner" },
  "uat":  { "OrganizationId": "...", "Url": "https://contoso-uat.crm5.dynamics.com", "StorageAlias": "primary", "DeletePolicy": "Retain" }
}
```

| 마이그레이션 방식 | 할 일 |
|---|---|
| 레코드와 `ams_attachmentreference` 행을 같이 옮김 (ID 유지) | 설정만 추가. 끝 |
| 레코드만 옮김 (ID 유지, environment 복사 포함) | `ams-migrate relink --env uat` : Blob 메타데이터로 참조 행을 다시 만듦 |
| 레코드 ID가 바뀜 | `ams-migrate relink --env uat --id-map ids.csv` (`이전ID,새ID`) |
| 마이그레이션이 파일 본문까지 복사함 | 위 명령에 `--clear-copied-bodies` 추가 |

**안전장치:** 각 Blob에는 업로드한 environment의 organization id가 태그(`ams_ownerorg`)로 남습니다.
기본 정책 `DeleteIfOwner`에서는 업로드한 environment만 Blob을 지울 수 있어서, UAT에서 레코드를 지워도 운영 파일은 남습니다.
자세한 내용: [docs/multi-environment.md](docs/multi-environment.md)

## 이미지 압축

- 대상: 2MB(`ThresholdBytes`) 넘는 JPEG, PNG, WebP. GIF, HEIC, TIFF 등은 그대로 저장합니다.
- 방법: EXIF 회전 반영 → 긴 변 3840px로 축소 → 품질을 82부터 45까지 낮추며 원본의 20%(`TargetRatio`) 이하가 될 때까지 재인코딩.
- PNG는 손실 압축이 없어 축소만 합니다. `ConvertOpaquePngToJpeg=true`면 투명도 없는 PNG를 JPEG로 바꿉니다.
- 원본 보관: `KeepOriginal` (기본 false). true면 원본을 별도 컨테이너에 `OriginalAccessTier`(기본 Cold)로 보관합니다.
  Archive 계층은 다운로드 전에 몇 시간짜리 rehydrate가 필요합니다.
- SkiaSharp(MIT)를 썼습니다. ImageSharp는 매출 100만 달러 이상 회사에서 유료 라이선스가 필요합니다.

## 빌드와 테스트

```bash
dotnet build AttachmentStorage.slnx
dotnet test  tests/AttachmentStorage.Tests
```

설치 순서는 [docs/setup.md](docs/setup.md), 확인이 필요한 항목은 [docs/open-questions.md](docs/open-questions.md)에 있습니다.
