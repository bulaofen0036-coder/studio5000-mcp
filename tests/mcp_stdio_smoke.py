"""abmcp 协议层冒烟：经 stdio JSON-RPC 走 initialize → tools/list → 几个 tools/call。
用法：python -X utf8 mcp_stdio_smoke.py [abmcp.exe 路径] [要打开的 ACD]"""
import json
import os
import subprocess
import sys
import time

exe = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "bin", "abmcp.exe")
acd = sys.argv[2] if len(sys.argv) > 2 else None
p = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
seq = 0
fails = 0


def rpc(method, params=None, notify=False):
    global seq
    msg = {"jsonrpc": "2.0", "method": method}
    if params is not None:
        msg["params"] = params
    if not notify:
        seq += 1
        msg["id"] = seq
    p.stdin.write((json.dumps(msg, ensure_ascii=False) + "\n").encode("utf-8"))
    p.stdin.flush()
    if notify:
        return None
    while True:
        line = p.stdout.readline()
        if not line:
            raise RuntimeError("服务端退出：" + p.stderr.read().decode("utf-8", "replace")[-2000:])
        resp = json.loads(line)
        if resp.get("id") == seq:
            return resp


def check(name, cond, detail=""):
    global fails
    print(("PASS " if cond else "FAIL ") + name + ("" if cond else "  ← " + detail[:500]))
    if not cond:
        fails += 1


def call(tool, args=None):
    t = time.time()
    r = rpc("tools/call", {"name": tool, "arguments": args or {}})
    text = r["result"]["content"][0]["text"]
    try:
        body = json.loads(text)
    except json.JSONDecodeError:
        body = text
    return body, time.time() - t


init = rpc("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "0"}})
check("initialize", init.get("result", {}).get("serverInfo", {}).get("name") == "abmcp", json.dumps(init, ensure_ascii=False))
rpc("notifications/initialized", notify=True)
tools = rpc("tools/list")["result"]["tools"]
names = {t["name"] for t in tools}
check(f"tools/list 共 {len(tools)} 个", len(tools) >= 35, ",".join(sorted(names)))
for must in ["Bootstrap", "OpenProject", "WriteRungs", "WriteStRoutine", "VerifyProject", "LocateBuildError", "DeleteComponents", "CheckProject"]:
    check(f"有工具 {must}", must in names)
missing_desc = [t["name"] for t in tools if not t.get("description")]
check("每个工具都有描述", not missing_desc, ",".join(missing_desc))
b, _ = call("Bootstrap")
check("Bootstrap ok", isinstance(b, dict) and b.get("ok") is True, str(b))
g, _ = call("GetAuthoringGuide", {"topic": "st"})
check("GetAuthoringGuide(st) 返回文本", isinstance(g, str) and "END_IF" in g, str(g))
e, _ = call("GetProjectOverview")
check("未开工程 → ok=false 且有中文原因", isinstance(e, dict) and e.get("ok") is False and "OpenProject" in e.get("error", ""), str(e))
bad, _ = call("WriteRungs", {"program": "P", "routine": "R", "rungs": "[\"XIC(A OTE(B);\"]"})
check("参数经 MCP 传入、错误原样回来", isinstance(bad, dict) and bad.get("ok") is False, str(bad))
if acd:
    o, dt = call("OpenProject", {"path": acd})
    check(f"OpenProject 经 MCP（{dt:.1f}s）", o.get("ok") is True, str(o))
    ov, dt = call("GetProjectOverview")
    check(f"GetProjectOverview 常驻后（{dt*1000:.0f}ms）", ov.get("ok") is True, str(ov))
    v, dt = call("VerifyProject", {"locate": False})
    check(f"VerifyProject 经 MCP（{dt:.1f}s）", v.get("ok") is True, str(v))
    c, _ = call("CloseProject", {"discard": True})
    check("CloseProject", c.get("ok") is True, str(c))
p.stdin.close()
p.wait(timeout=60)
print(f"\n合计 FAIL {fails}")
sys.exit(fails)
