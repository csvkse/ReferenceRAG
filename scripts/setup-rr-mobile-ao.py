"""python3 scripts/setup-rr-mobile-ao.py /path/to/agentctl.py
为当前项目补齐 AO 本地专家。已有条目保留，避免覆盖人工调整。
经授权后按角色单独派单，例如 run --specialist local:rr/browser --task task.json。
"""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
COMMON = (
    "按授权范围只读调研。按路由记录版本、证据来源、复现条件、影响、根因、建议和回归断言。"
    "区分实测、源码风险、未覆盖。缺少能力时返回 AO_BLOCKED: 及缺失项，禁止编造通过。"
)
ROLES = {
    "frontend": ("RR 前端响应式审查", "逐路由组件与共享样式证据",
        "从 wwwroot/app/router/index.js 和 navigation/registry.js 枚举去重页面，单列登录、重定向、别名。"
        "沿 MainLayout、共享组件、页面、弹窗追踪布局约束与断点。核查标签、卡头操作和表单的内部裁剪。"),
    "backend": ("RR 宿主与接口审查", "版本对应关系与数据契约",
        "核对 WebHost、静态资源基路径、直连和嵌入边界。沿 app/api 到 ApiHost/Controllers 追踪长字段、总数与分页。"
        "区分未授权、接口失败、空列表与有数据，明确哪些数据状态未能触发，避免将布局问题归因于 API。"),
    "browser": ("RR 浏览器验收", "逐路由视口与交互记录",
        "对比目标静态资源与工作区版本或摘要，记录实际 frame、视口和最终路由。测试 320/390/768 及桌面。"
        "检查局部 scrollWidth/clientWidth、重叠、关键操作可触达性，验证切换和弹窗。空态不能证明有数据通过。"
        "仅用获准的只读数据或隔离夹具覆盖长值、多行及非空列表，标明模拟来源。"),
    "review": ("RR 验收复核", "路由差集与派单证据",
        "从实际路由清单计算分母，按最终路由去重，列出遗漏、重定向、重复和版本不一致。分开统计访问与功能验证。"
        "核对 adviceId、每节点 runId、traceId、effectiveSpecSha256、终态和证据。advise 仅为预检。"
        "原生子代理单列会话标识与结果，缺少 AO 回执时明确标注，不能计为 AO 执行。"),
}


def setup(cli):
    def invoke(group, command, *args):
        subprocess.run([sys.executable, "-I", "-B", cli, group, command,
                        "--workspace", str(ROOT), *args], cwd=ROOT, check=True)

    for group in ("prompts", "specialists"):
        invoke(group, "init", "--local")
    refs = []
    for name, (title, output, body) in ROLES.items():
        prompt = f"projects/rr-{name}"
        role = f"rr/{name}"
        refs.append("local:" + role)
        if not (ROOT / ".ao/prompts" / (prompt + ".json")).exists():
            invoke("prompts", "add", "--local", "--id", prompt, "--title", title,
                   "--summary", output, "--content", COMMON + body)
        if not (ROOT / ".ao/specialists" / (role + ".json")).exists():
            spec = dict(schemaVersion=1, id=role, title=title, tags=["rr", "mobile"],
                        charter=dict(role=title, deliverables=[output]),
                        bindings=dict(promptTemplate=["local:" + prompt], promptView="full"))
            with tempfile.TemporaryDirectory() as tmp:
                manifest = Path(tmp) / "spec.json"
                manifest.write_text(json.dumps(spec, ensure_ascii=False), encoding="utf-8")
                invoke("specialists", "add", "--local", "--file", str(manifest))
        invoke("prompts", "render", "--id", "local:" + prompt)
    for group in ("prompts", "specialists"):
        invoke(group, "lint", "--scope", "local")
    invoke("specialists", "resolve", "--refs", ",".join(refs), "--merge", "strict")


if __name__ == "__main__":
    setup(str(Path(sys.argv[1]).resolve()))
