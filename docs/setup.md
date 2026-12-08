# 설치 순서

## 1. Azure 리소스

| 리소스 | 메모 |
|---|---|
| Storage account (첨부용) | StorageV2, 계층 Hot. 컨테이너 `crm-attachments`, (원본 보관 시) `crm-attachments-originals`. **Blob soft delete 14일 이상과 versioning 켜기 권장** |
| Function App | Flex Consumption, .NET 10 isolated, system-assigned managed identity 켜기 |
| Storage account (Functions 내부용) | `AzureWebJobsStorage`. 큐 `attachment-events`가 여기 생김 |
| Application Insights | 로그 |

Function App의 managed identity에 첨부용 Storage account에 대한 역할 부여:

```bash
az role assignment create --assignee <function-principal-id> --role "Storage Blob Data Owner" --scope <storage-account-id>
az role assignment create --assignee <function-principal-id> --role "Storage Blob Delegator"  --scope <storage-account-id>
```

> GUESS: index tag 읽기/쓰기와 tag 검색 때문에 Data Owner로 적었습니다. 사내 정책상 Owner가 어렵다면
> Data Contributor + tags 권한(custom role)으로 되는지 PoC에서 확인하세요.

설정은 `src/AttachmentStorage.Functions/local.settings.sample.json`의 키를 Function App 설정에 넣습니다.

## 2. Dataverse

### 2-1. 애플리케이션 사용자

Power Platform 관리 센터 → Environment → Settings → Users + permissions → Application users →
Function App managed identity의 **Application (client) ID**로 추가. 보안 역할(새로 만들기 권장):

| 테이블 | 권한 |
|---|---|
| Note (annotation) | Read, Write (Organization) |
| Attachment (activitymimeattachment) | Read, Write (Organization) |
| Email | Read (Organization) |
| Attachment Reference (ams_attachmentreference) | Create, Read, Write, Delete (Organization) |

### 2-2. 테이블 `ams_attachmentreference`

Publisher prefix `ams` 가정. 소유권: Organization.

| 표시 이름 | 스키마 이름 | 형식 | 메모 |
|---|---|---|---|
| File Name | ams_name | Text 400 | 기본 이름 열 |
| Object Id | ams_objectid | Text 36 | 노트/첨부 레코드 ID. **대체 키 `ams_objectid_key`** |
| Object Type | ams_objecttype | Text 50 | annotation / activitymimeattachment |
| Storage Alias | ams_storagealias | Text 50 | 예: primary |
| Blob Path | ams_blobpath | Text 1000 | |
| Original Blob Path | ams_originalblobpath | Text 1000 | 원본 보관 시 |
| Mime Type | ams_mimetype | Text 200 | 원래 형식 |
| Stored Mime Type | ams_storedmimetype | Text 200 | 압축 후 형식 |
| Original Size | ams_originalsize | Whole number | bytes |
| Stored Size | ams_storedsize | Whole number | bytes |
| Compressed | ams_compressed | Yes/No | |
| SHA-256 | ams_sha256 | Text 64 | 원본 해시 |
| Owner Organization Id | ams_ownerorganizationid | Text 36 | 업로드한 environment |

노트에는 사용자 지정 열을 붙일 수 없어서 lookup 대신 텍스트 ID로 연결합니다.

### 2-3. Webhook 등록 (Plugin Registration Tool)

1. Register New Web Hook: Endpoint URL `https://<func>.azurewebsites.net/api/dataverse/webhook`,
   Authentication `WebhookKey`, 값은 Function의 function key.
2. 아래 단계를 모두 **Asynchronous, PostOperation** 으로 등록:
   - Create / annotation
   - Create / activitymimeattachment
   - Delete / annotation
   - Delete / activitymimeattachment

### 2-4. 다운로드 Custom API

1. `src/AttachmentStorage.Plugins`를 빌드하고 (`sn -k ams.snk`로 키 생성 후) 어셈블리 등록.
2. Custom API 만들기: Unique name `ams_GetAttachmentUrl`, Binding Unbound, Is Function **No**, Plugin Type `AttachmentStorage.Plugins.GetAttachmentUrlPlugin`.
   - Request parameters: `ObjectType` (String), `ObjectId` (String), `Original` (Boolean, optional)
   - Response properties: `Url` (String), `FileName` (String), `Compressed` (Boolean)
3. 환경 변수 만들기: `ams_FunctionBaseUrl` (Text), `ams_FunctionKey` (Secret, Key Vault 연동 권장. Text도 동작).
4. 웹 리소스 `ams_/scripts/download.js` (`webresources/ams_download.js`) 업로드 후 명령 버튼 연결:
   - 이메일 폼의 첨부 subgrid: `AMS.Download.openSelected`, 매개변수 `SelectedControlSelectedItemIds`, 문자열 `activitymimeattachment`
   - 노트 subgrid/view: 같은 함수, 문자열 `annotation`
5. (선택, 실험) `RehydrateOnRetrievePlugin`을 Retrieve / annotation, PostOperation, Synchronous로 등록하면
   documentbody를 읽는 기존 연동이 계속 동작합니다. UI 기본 다운로드에 효과가 있는지는 PoC 필요.

## 3. 기존 파일 이동 (약 480GB, 8만 개)

```bash
cd src/AttachmentStorage.Migration
az login                                   # 또는 managed identity가 있는 VM/Container Apps Job에서 실행
dotnet run -- migrate --env prod --dry-run           # 개수와 용량만 확인
dotnet run -- migrate --env prod --max 200           # 시험 이동
dotnet run -- migrate --env prod --parallel 8        # 전체. Ctrl+C로 멈추고 다시 실행해도 이어서 진행
```

- 예상 속도 (GUESS): 파일당 Dataverse 읽기 1~3초, 병렬 8이면 초당 3~6개 → 8만 개에 약 4~8시간.
  Dataverse service protection limit(사용자당 5분에 6,000 요청, 실행 시간 20분)에 걸리면 SDK가 자동으로 기다립니다.
- 업무 시간을 피해 `--created-before`로 나눠 돌리거나, 밤에 실행하세요.
- 되돌리기: `dotnet run -- restore --env prod --table annotation --id <guid>`

## 4. 운영

- 매일 18:00 UTC(03:00 KST) `NightlySweep`이 실시간 처리에서 빠진 파일(초안 이메일 첨부, 실패 건)을 최대 5,000개 옮깁니다.
- 큐에서 5번 실패한 메시지는 `attachment-events-poison`에 남습니다. 밤 sweep이 다시 시도합니다.
- `DeletePolicy=TagAsDeleted`를 쓰면 `ams-migrate purge-deleted --alias primary --before 2026-11-01`로 정리합니다.
