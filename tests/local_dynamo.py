"""Optional loopback-only Moto transport for the C# regression harness.

Uses the installed Moto DynamoDB emulator without Flask. This is a local test
substitute, not a claim that AWS integration has been tested.
"""
from http.server import HTTPServer, BaseHTTPRequestHandler
from botocore.awsrequest import AWSRequest
from moto.dynamodb.responses import DynamoHandler


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", "0")))
        headers = dict(self.headers.items())
        request = AWSRequest(data=body, headers=headers, method="POST", url="https://dynamodb.us-east-1.amazonaws.com/").prepare()
        status, response_headers, response = DynamoHandler.dispatch(request, request.url, headers)
        self.send_response(status)
        for key, value in response_headers.items():
            if key.lower() not in ("content-length", "transfer-encoding"):
                self.send_header(key, str(value))
        encoded = response.encode() if isinstance(response, str) else response
        self.send_header("Content-Length", str(len(encoded)))
        self.end_headers()
        self.wfile.write(encoded)

    def log_message(self, *_):
        pass


print("Local Moto DynamoDB listening on 127.0.0.1:18000", flush=True)
HTTPServer(("127.0.0.1", 18000), Handler).serve_forever()
