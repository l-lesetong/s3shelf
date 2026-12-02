"""S3 Signature Version 2 for the bundled AWS CLI."""

import base64
from email.utils import formatdate
import hashlib
import hmac
import os
import time
from urllib.parse import quote, unquote, urlencode, urlsplit, urlunsplit

from botocore import UNSIGNED
from botocore.auth import AUTH_TYPE_MAPS, BaseSigner
from botocore.exceptions import NoCredentialsError


SIGNED_QUERY = frozenset("""
    accelerate acl analytics cors delete inventory lifecycle location logging metrics
    notification object-lock partNumber policy replication requestPayment restore
    retention legal-hold ownershipControls policyStatus publicAccessBlock select
    select-type tagging torrent uploadId uploads versionId versioning versions website
    response-cache-control response-content-disposition response-content-encoding
    response-content-language response-content-type response-expires
""".split())


def canonical_resource(request, url):
    path = url.path or "/"
    bucket = request.context.get("s3_redirect", {}).get("bucket")
    if request.auth_path:
        path = request.auth_path.partition("?")[0] or "/"
    elif isinstance(bucket, str) and url.hostname:
        endpoint = urlsplit(os.environ.get("S3SHELF_SIGV2_ENDPOINT", "")).hostname
        host = url.hostname
        if endpoint:
            virtual = host == bucket.lower() + "." + endpoint
        else:
            suffix = host.removeprefix(bucket.lower() + ".")
            virtual = suffix != host and (suffix.startswith(("s3.", "s3-")) or suffix.endswith(".vpce.amazonaws.com"))
        if virtual:
            path = "/" + quote(bucket, safe="") + path
    subresources = []
    for item in url.query.split("&"):
        name, separator, value = item.partition("=")
        if name in SIGNED_QUERY:
            subresources.append((name, separator + unquote(value)))
    if subresources:
        path += "?" + "&".join(name + value for name, value in sorted(subresources))
    return path


class S3V2Auth(BaseSigner):
    def __init__(self, credentials):
        self.credentials = credentials

    def signature(self, request, url, date):
        headers = request.headers
        canonical_headers = []
        for key in sorted({key.lower() for key in headers if key.lower().startswith("x-amz-")}):
            values = ",".join(value.strip() for value in headers.get_all(key))
            canonical_headers.append(f"{key}:{values}\n")
        payload = "\n".join((request.method.upper(), headers.get("Content-MD5", "").strip(),
                             headers.get("Content-Type", "").strip(), date, ""))
        payload += "".join(canonical_headers) + canonical_resource(request, url)
        digest = hmac.new(self.credentials.secret_key.encode(), payload.encode(), hashlib.sha1).digest()
        return base64.b64encode(digest).decode("ascii")

    def prepare(self, request):
        if self.credentials is None:
            raise NoCredentialsError()
        for key in ("Authorization", "Date", "X-Amz-Date", "X-Amz-Security-Token"):
            del request.headers[key]
        if self.credentials.token:
            request.headers["X-Amz-Security-Token"] = self.credentials.token
        return urlsplit(request.url)

    def add_auth(self, request):
        url = self.prepare(request)
        date = formatdate(usegmt=True)
        request.headers["Date"] = date
        signature = self.signature(request, url, date)
        request.headers["Authorization"] = f"AWS {self.credentials.access_key}:{signature}"


class S3V2QueryAuth(S3V2Auth):
    def __init__(self, credentials, expires=3600):
        super().__init__(credentials)
        self.expires = int(expires)

    def add_auth(self, request):
        url = self.prepare(request)
        expires = str(int(time.time()) + self.expires)
        signature = self.signature(request, url, expires)
        auth = [("AWSAccessKeyId", self.credentials.access_key), ("Expires", expires), ("Signature", signature)]
        if self.credentials.token:
            auth.append(("x-amz-security-token", self.credentials.token))
        query = "&".join(part for part in (url.query, urlencode(auth, quote_via=quote)) if part)
        request.url = urlunsplit(url._replace(query=query))


def choose_signer(signature_version, **kwargs):
    return None if signature_version is UNSIGNED else "s3shelf-v2"


def awscli_initialize(events):
    AUTH_TYPE_MAPS.update({"s3shelf-v2": S3V2Auth, "s3shelf-v2-query": S3V2QueryAuth})
    events.register_first("choose-signer.s3", choose_signer)
