"""Interactive OAuth authorization for the native Schwab brokerage factory."""

import getpass
import secrets
import sys
import webbrowser
from urllib.parse import parse_qs, urlencode, urlsplit


def extract_code(callback, redirect_uri, expected_state):
    """Validate the registered callback and return the decoded, single-use code."""
    received = urlsplit(callback)
    expected = urlsplit(redirect_uri)
    def endpoint(url):
        return url.scheme, url.hostname, url.port or 443, url.path or "/"

    if received.username or received.fragment or endpoint(received) != endpoint(expected):
        raise ValueError("返回地址与 Schwab 注册的回调地址不匹配。")
    values = parse_qs(received.query, keep_blank_values=True)
    if any(values.get(k) != v for k, v in parse_qs(expected.query, keep_blank_values=True).items()):
        raise ValueError("返回地址缺少注册回调地址中的固定参数。")
    if "error" in values:
        raise ValueError("Schwab 未批准本次授权。")
    if values.get("state") != [expected_state]:
        raise ValueError("OAuth state 不匹配，请重新授权。")
    codes = values.get("code", [])
    if len(codes) != 1 or not codes[0]:
        raise ValueError("回调地址缺少有效的授权码。")
    return codes[0]


def get_authorization_code(app_key, redirect_uri):
    """Prompt on the local terminal without logging or persisting the returned code."""
    if not sys.stdin.isatty():
        raise ValueError("Schwab 授权需要交互式终端，或通过环境变量提供一次性授权码。")
    parsed = urlsplit(redirect_uri)
    if parsed.scheme != "https" or not parsed.hostname or parsed.fragment or parsed.username:
        raise ValueError("SCHWAB_REDIRECT_URI 必须是 Schwab 应用注册的 HTTPS 回调地址。")
    state = secrets.token_urlsafe(32)
    query = urlencode({
        "response_type": "code", "client_id": app_key, "redirect_uri": redirect_uri, "state": state
    })
    url = "https://api.schwabapi.com/v1/oauth/authorize?" + query
    if not webbrowser.open_new_tab(url):
        print("请在浏览器打开以下 Schwab 授权链接：", url, file=sys.stderr)
    print("完成 Schwab 授权后，请复制浏览器地址栏中的完整回调地址。", file=sys.stderr)
    try:
        callback = getpass.getpass("回调地址（输入隐藏）：").strip()
    except EOFError as error:
        raise ValueError("已取消 Schwab 授权。") from error
    return extract_code(callback, redirect_uri, state)
