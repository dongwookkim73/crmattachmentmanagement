using System;
using Microsoft.Xrm.Sdk;

namespace AttachmentStorage.Plugins
{
    /// <summary>
    /// OPTIONAL, EXPERIMENTAL. Register on Retrieve of annotation (and/or activitymimeattachment), PostOperation,
    /// synchronous. When the caller asked for the file body and it was moved, the plugin fetches the file from
    /// storage and puts it in the response, so existing integrations that read documentbody keep working.
    ///
    /// GUESS / to verify in the PoC: the model-driven app's own download button may not use Retrieve
    /// (it can use the block download messages), in which case this does not help the UI and the
    /// "Download" command (ams_GetAttachmentUrl) is the way users open files.
    /// Cost: every such Retrieve now downloads the file; plugins have a 2-minute limit.
    /// </summary>
    public sealed class RehydrateOnRetrievePlugin : IPlugin
    {
        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            if (!string.Equals(context.MessageName, "Retrieve", StringComparison.OrdinalIgnoreCase)
                || !context.OutputParameters.Contains("BusinessEntity"))
            {
                return;
            }

            var entity = context.OutputParameters["BusinessEntity"] as Entity;
            if (entity == null)
            {
                return;
            }

            var bodyColumn = entity.LogicalName == "annotation" ? "documentbody"
                : entity.LogicalName == "activitymimeattachment" ? "body"
                : null;
            if (bodyColumn == null)
            {
                return;
            }

            var columnSet = context.InputParameters.Contains("ColumnSet") ? context.InputParameters["ColumnSet"] as Microsoft.Xrm.Sdk.Query.ColumnSet : null;
            var askedForBody = columnSet != null && (columnSet.AllColumns || columnSet.Columns.Contains(bodyColumn));
            if (!askedForBody || !string.IsNullOrEmpty(entity.GetAttributeValue<string>(bodyColumn)))
            {
                return;
            }

            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var client = FunctionClient.Create(factory.CreateOrganizationService(null));
            var content = client.Post<ContentResponse>("internal/content", new DownloadRequest
            {
                OrganizationId = context.OrganizationId.ToString("D"),
                ObjectId = entity.Id.ToString("D"),
                UserId = context.UserId.ToString("D"),
            });

            if (content != null)
            {
                entity[bodyColumn] = content.Body;
            }
        }
    }
}
