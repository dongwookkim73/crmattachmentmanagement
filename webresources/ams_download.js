// Web resource: ams_/scripts/download.js
// Opens a file that was moved to external storage, through the ams_GetAttachmentUrl Custom API.
// Wire it to command bar buttons:
//   - Note form / timeline custom command:      AMS.Download.openNote(PrimaryControl)
//   - Email "Attachments" subgrid button:      AMS.Download.openSelected(SelectedControlSelectedItemIds, "activitymimeattachment")
//   - Notes subgrid / view button:              AMS.Download.openSelected(SelectedControlSelectedItemIds, "annotation")
var AMS = window.AMS || {};
AMS.Download = (function () {
    "use strict";

    function getUrl(objectType, objectId, original) {
        var request = {
            ObjectType: objectType,
            ObjectId: objectId.replace(/[{}]/g, "").toLowerCase(),
            Original: !!original,
            getMetadata: function () {
                return {
                    boundParameter: null,
                    operationType: 0, // action
                    operationName: "ams_GetAttachmentUrl",
                    parameterTypes: {
                        ObjectType: { typeName: "Edm.String", structuralProperty: 1 },
                        ObjectId: { typeName: "Edm.String", structuralProperty: 1 },
                        Original: { typeName: "Edm.Boolean", structuralProperty: 1 }
                    }
                };
            }
        };
        return Xrm.WebApi.online.execute(request).then(function (response) {
            if (!response.ok) { throw new Error("HTTP " + response.status); }
            return response.json();
        });
    }

    function open(objectType, objectId, original) {
        Xrm.Utility.showProgressIndicator("파일을 여는 중...");
        return getUrl(objectType, objectId, original)
            .then(function (result) {
                Xrm.Utility.closeProgressIndicator();
                // The link is read-only and expires after a few minutes.
                Xrm.Navigation.openUrl(result.Url);
            })
            .catch(function (error) {
                Xrm.Utility.closeProgressIndicator();
                Xrm.Navigation.openErrorDialog({ message: "파일을 열 수 없습니다: " + (error.message || error) });
            });
    }

    return {
        open: open,
        openNote: function (primaryControl) {
            var id = primaryControl.data.entity.getId();
            return open("annotation", id, false);
        },
        openSelected: function (selectedIds, objectType) {
            if (!selectedIds || selectedIds.length === 0) { return; }
            selectedIds.forEach(function (id) { open(objectType, id, false); });
        }
    };
})();
window.AMS = AMS;
