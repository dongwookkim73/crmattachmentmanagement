using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace AttachmentStorage.Plugins
{
    /// <summary>
    /// Calls the Azure Function's internal endpoints. The URL and key come from two Dataverse environment
    /// variables, so each environment (prod, UAT, a copy) can point at its own Function app:
    ///   ams_FunctionBaseUrl  (Text)    e.g. https://ams-func.azurewebsites.net
    ///   ams_FunctionKey      (Secret backed by Key Vault, or Text)
    /// </summary>
    internal sealed class FunctionClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        private readonly string _baseUrl;
        private readonly string _key;

        private FunctionClient(string baseUrl, string key)
        {
            _baseUrl = baseUrl.TrimEnd('/');
            _key = key;
        }

        public static FunctionClient Create(IOrganizationService systemService)
        {
            var baseUrl = EnvironmentVariables.Get(systemService, "ams_FunctionBaseUrl");
            var key = EnvironmentVariables.Get(systemService, "ams_FunctionKey");
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidPluginExecutionException("Environment variables ams_FunctionBaseUrl and ams_FunctionKey must be set.");
            }

            return new FunctionClient(baseUrl, key);
        }

        public TResponse Post<TResponse>(string route, object request) where TResponse : class
        {
            var json = Serialize(request);
            using (var message = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/api/" + route))
            {
                message.Headers.Add("x-functions-key", _key);
                message.Content = new StringContent(json, Encoding.UTF8, "application/json");
                using (var response = Http.SendAsync(message).GetAwaiter().GetResult())
                {
                    if ((int)response.StatusCode == 404)
                    {
                        return null;
                    }

                    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidPluginExecutionException("Attachment storage returned " + (int)response.StatusCode + ": " + text);
                    }

                    return Deserialize<TResponse>(text);
                }
            }
        }

        private static string Serialize(object value)
        {
            var serializer = new DataContractJsonSerializer(value.GetType());
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }

        private static T Deserialize<T>(string json)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(json)))
            {
                return (T)serializer.ReadObject(stream);
            }
        }
    }

    [DataContract]
    internal sealed class DownloadRequest
    {
        [DataMember(Name = "organizationId")] public string OrganizationId { get; set; }
        [DataMember(Name = "objectId")] public string ObjectId { get; set; }
        [DataMember(Name = "original")] public bool Original { get; set; }
        [DataMember(Name = "userId")] public string UserId { get; set; }
    }

    [DataContract]
    internal sealed class DownloadUrlResponse
    {
        [DataMember(Name = "url")] public string Url { get; set; }
        [DataMember(Name = "fileName")] public string FileName { get; set; }
        [DataMember(Name = "contentType")] public string ContentType { get; set; }
        [DataMember(Name = "compressed")] public bool Compressed { get; set; }
    }

    [DataContract]
    internal sealed class ContentResponse
    {
        [DataMember(Name = "fileName")] public string FileName { get; set; }
        [DataMember(Name = "contentType")] public string ContentType { get; set; }
        [DataMember(Name = "body")] public string Body { get; set; }
    }

    internal static class EnvironmentVariables
    {
        private const int SecretType = 100000005;

        public static string Get(IOrganizationService service, string schemaName)
        {
            var query = new QueryExpression("environmentvariabledefinition")
            {
                ColumnSet = new ColumnSet("defaultvalue", "type"),
                TopCount = 1,
            };
            query.Criteria.AddCondition("schemaname", ConditionOperator.Equal, schemaName);
            var valueLink = query.AddLink("environmentvariablevalue", "environmentvariabledefinitionid", "environmentvariabledefinitionid", JoinOperator.LeftOuter);
            valueLink.EntityAlias = "v";
            valueLink.Columns = new ColumnSet("value");

            var definition = service.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (definition == null)
            {
                return null;
            }

            var type = definition.GetAttributeValue<OptionSetValue>("type");
            if (type != null && type.Value == SecretType)
            {
                var request = new OrganizationRequest("RetrieveEnvironmentVariableSecretValue");
                request["EnvironmentVariableName"] = schemaName;
                var response = service.Execute(request);
                return response.Results["EnvironmentVariableSecretValue"] as string;
            }

            var value = definition.GetAttributeValue<AliasedValue>("v.value")?.Value as string;
            return string.IsNullOrEmpty(value) ? definition.GetAttributeValue<string>("defaultvalue") : value;
        }
    }
}
