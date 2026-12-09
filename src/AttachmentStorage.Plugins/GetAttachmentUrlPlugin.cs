using System;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace AttachmentStorage.Plugins
{
    /// <summary>
    /// Implements the unbound Custom API "ams_GetAttachmentUrl".
    ///   In:  ObjectType (string: annotation | activitymimeattachment), ObjectId (string GUID), Original (bool, optional)
    ///   Out: Url (string), FileName (string), Compressed (bool)
    /// The record is first retrieved as the calling user, so Dataverse security decides access exactly as it
    /// does for the record itself. Only then is the Function asked for a 5-minute read-only link.
    /// </summary>
    public sealed class GetAttachmentUrlPlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            var objectType = (context.InputParameters["ObjectType"] as string ?? string.Empty).ToLowerInvariant();
            if (objectType != "annotation" && objectType != "activitymimeattachment")
            {
                throw new InvalidPluginExecutionException("ObjectType must be annotation or activitymimeattachment.");
            }

            if (!Guid.TryParse(context.InputParameters["ObjectId"] as string, out var objectId))
            {
                throw new InvalidPluginExecutionException("ObjectId must be a GUID.");
            }

            var original = context.InputParameters.Contains("Original") && context.InputParameters["Original"] is bool b && b;

            // Throws "principal user is missing prvRead..." when the user may not see the record.
            var userService = factory.CreateOrganizationService(context.UserId);
            userService.Retrieve(objectType, objectId, new ColumnSet("filename"));

            var systemService = factory.CreateOrganizationService(null);
            var client = FunctionClient.Create(systemService);
            var response = client.Post<DownloadUrlResponse>("internal/download-url", new DownloadRequest
            {
                OrganizationId = context.OrganizationId.ToString("D"),
                ObjectId = objectId.ToString("D"),
                Original = original,
                UserId = context.UserId.ToString("D"),
            });

            if (response == null)
            {
                throw new InvalidPluginExecutionException("This file is not in external storage.");
            }

            tracing.Trace("Issued download link for {0} {1}", objectType, objectId);
            context.OutputParameters["Url"] = response.Url;
            context.OutputParameters["FileName"] = response.FileName;
            context.OutputParameters["Compressed"] = response.Compressed;
        }
    }
}
