# 여러 environment에서 같은 스토리지 쓰기

## 원리

1. Dataverse의 참조 행(`ams_attachmentreference`)에는 `ams_storagealias`(예: `primary`)와 `ams_blobpath`만 있습니다.
   스토리지 계정 URL, environment URL, organization id는 경로에 들어가지 않습니다.
2. 각 environment가 쓰는 Function 설정에서 alias를 실제 계정에 연결합니다. 같은 alias → 같은 계정이면 같은 파일입니다.
3. Blob에는 원래 레코드 ID, 파일 이름, 형식, 크기, 해시, 업로드한 organization id가 메타데이터와 index tag로 들어 있어서,
   Dataverse 쪽 참조 행이 없더라도 Blob만 보고 참조를 다시 만들 수 있습니다 (`relink`).

## 설정 예

하나의 Function App이 여러 environment를 처리할 수 있습니다. Webhook payload의 organization id로 environment를 찾습니다.

```
AttachmentStorage__StorageAccounts__primary__BlobServiceUri = https://contosoattach.blob.core.windows.net
AttachmentStorage__Environments__prod__OrganizationId       = <prod org id>
AttachmentStorage__Environments__prod__Url                  = https://contoso.crm5.dynamics.com
AttachmentStorage__Environments__prod__StorageAlias         = primary
AttachmentStorage__Environments__uat__OrganizationId        = <uat org id>
AttachmentStorage__Environments__uat__Url                   = https://contoso-uat.crm5.dynamics.com
AttachmentStorage__Environments__uat__StorageAlias          = primary
AttachmentStorage__Environments__uat__DeletePolicy          = Retain
AttachmentStorage__Environments__uat__OffloadEnabled        = true
```

- `StorageAlias`: 새 업로드가 갈 곳. 
- `ReadableStorageAliases`: 다른 alias로 저장된 레코드를 옮겨 왔을 때 읽기를 허용할 alias 목록.
  예) 운영은 `prod-store`, 새 environment는 `new-store`에 쓰지만 옮겨 온 레코드는 `prod-store`를 읽어야 할 때.
- organization id 확인: Power Platform 관리 센터 → Environment → Details, 또는 Web API `WhoAmI`의 `OrganizationId`.

## 삭제 정책

| 값 | 동작 |
|---|---|
| `DeleteIfOwner` (기본) | Blob 태그의 `ams_ownerorg`가 이 environment일 때만 삭제. 다른 environment에서 옮겨 온 파일은 참조 행만 지움 |
| `Retain` | Blob은 절대 지우지 않고 참조 행만 지움 (복사본·테스트 environment 권장) |
| `TagAsDeleted` | 지우지 않고 `ams_deleted=true`, `ams_deletedon=날짜` 태그. `purge-deleted`로 나중에 정리 |

주의: 운영에서 레코드를 지우면 (owner이므로) Blob이 지워지고, 그 레코드를 가리키던 UAT 레코드는 파일을 잃습니다.
UAT가 운영 파일을 오래 참조해야 한다면 운영도 `TagAsDeleted`로 두고 정리 시점을 늦추거나, Blob soft delete 기간을 길게 잡으세요.

## Environment 복사 (Full copy)

복사된 environment는 organization id가 새로 생기고, 레코드 ID와 참조 행은 그대로 복사됩니다.
새 organization id를 설정에 추가하고 `DeletePolicy=Retain`으로 두면 바로 같은 파일을 엽니다.
Function URL과 키는 복사본의 환경 변수(`ams_FunctionBaseUrl`, `ams_FunctionKey`)에서 바꿀 수 있습니다.
