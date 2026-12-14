using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.Runtime.Internal;
using Amazon.Runtime.Internal.Auth;
using Amazon.S3;

namespace S3Shelf
{
    internal class S3SigningClient : AmazonS3Client
    {
        internal S3SigningClient(AWSCredentials credentials, AmazonS3Config config, bool useV2)
            : base(credentials, config)
        {
            if (useV2) RuntimePipeline.ReplaceHandler<Signer>(new LegacySigner(credentials));
        }

        private sealed class LegacySigner : PipelineHandler
        {
            private static readonly HashSet<string> SignedParameters = new HashSet<string>(StringComparer.Ordinal)
            {
                "accelerate", "acl", "analytics", "cors", "delete", "inventory", "legal-hold", "lifecycle", "location", "logging",
                "metrics", "notification", "object-lock", "ownershipControls", "partNumber", "policy", "policyStatus",
                "publicAccessBlock", "replication", "requestPayment", "restore", "retention", "select", "select-type",
                "tagging", "torrent", "uploadId", "uploads", "versionId", "versioning", "versions", "website",
                "response-cache-control", "response-content-disposition", "response-content-encoding",
                "response-content-language", "response-content-type", "response-expires"
            };
            private readonly AWSCredentials credentials;

            internal LegacySigner(AWSCredentials credentials) { this.credentials = credentials; }

            public override void InvokeSync(IExecutionContext context)
            {
                Sign(context.RequestContext, credentials.GetCredentials());
                base.InvokeSync(context);
            }

            public override async Task<T> InvokeAsync<T>(IExecutionContext context)
            {
                Sign(context.RequestContext, await credentials.GetCredentialsAsync().ConfigureAwait(false));
                return await base.InvokeAsync<T>(context).ConfigureAwait(false);
            }

            private static void Sign(IRequestContext context, ImmutableCredentials keys)
            {
                var request = context.Request;
                request.UseChunkEncoding = false;
                if (keys.UseToken) request.Headers["x-amz-security-token"] = keys.Token;
                // SDK v4 marshals some S3 subresources as ordinary query parameters.
                // Its V2 signer only includes entries in SubResources.
                var signable = request.Parameters.Where(parameter => SignedParameters.Contains(parameter.Key) &&
                    !request.SubResources.ContainsKey(parameter.Key)).ToArray();
                foreach (var parameter in signable) request.SubResources.Add(parameter.Key, parameter.Value);
                try { S3Signer.SignRequest(request, context.Metrics, keys.AccessKey, keys.SecretKey); }
                finally
                {
                    foreach (var parameter in signable) request.SubResources.Remove(parameter.Key);
                }
                context.IsSigned = true;
            }
        }
    }
}
