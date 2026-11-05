"""本地假的 OpenAI 兼容服务,只用于验证桌面版的工具调用链路。

没有真实密钥时,把模型设置指到 http://127.0.0.1:8791/v1 就能跑通:
第一轮返回一个 run_command 调用,拿到工具结果后返回最终答复。
"""

import http.server
import json

PORT = 8791


class Handler(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length") or 0)
        body = json.loads(self.rfile.read(length) or b"{}")
        messages = body.get("messages", [])
        tool_messages = [m for m in messages if m.get("role") == "tool"]

        if not tool_messages:
            message = {
                "role": "assistant",
                "content": "先确认一下当前目录。",
                "tool_calls": [
                    {
                        "id": "call_mock_1",
                        "type": "function",
                        "function": {
                            "name": "run_command",
                            "arguments": json.dumps(
                                {"command": "echo TALOS_AGENT_OK"}, ensure_ascii=False
                            ),
                        },
                    }
                ],
            }
        else:
            message = {
                "role": "assistant",
                "content": "命令执行过了,输出里能看到 TALOS_AGENT_OK。",
            }

        data = json.dumps({"choices": [{"message": message}]}, ensure_ascii=False).encode("utf-8")
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


if __name__ == "__main__":
    http.server.HTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
