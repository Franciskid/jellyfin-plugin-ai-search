"""Run the popup regression test in the WebEngine shipped by Media Player 1.12.0.

Install PyQt5==5.15.9, PyQtWebEngine==5.15.6, PyQt5-Qt5==5.15.2 and
PyQtWebEngine-Qt5==5.15.2, then run `python tests/test_popup_viewport.py`.
On macOS this engine requires an x86_64 Python interpreter.
"""

import sys
from pathlib import Path


WEB = Path(__file__).resolve().parents[1] / "Jellyfin.Plugin.AiSearch" / "Web"
FIXTURE = """<!doctype html><meta charset="utf-8">
<style>html, body { margin: 0; } main { min-height: 100vh; }</style>
<main>Jellyfin page</main>
<script>
window.ApiClient = {
    accessToken: function () { return 'test'; },
    getUrl: function (path) { return path; },
    ajax: function (request) {
        return Promise.resolve(request.url === 'AiSearch/Health'
            ? {enabled: true, configured: true} : {entries: []});
    }
};
</script>
<script src="ai-search.js"></script>
"""

CHECK_POPUP = """
(function () {
    var launcher = document.querySelector('.ais-fab');
    if (!launcher) { return null; }
    launcher.click();
    var overlay = document.querySelector('.ais-overlay');
    var panel = document.querySelector('.ais-panel');
    if (!overlay || !panel) { return {error: 'Popup did not open'}; }
    var rect = overlay.getBoundingClientRect();
    var bounds = panel.getBoundingClientRect();
    var backdrop = document.elementFromPoint(1, 1);
    if (backdrop === overlay) { backdrop.click(); }
    return {
        insetSupported: CSS.supports('inset', '0'),
        viewport: [0, 0, innerWidth, innerHeight],
        overlay: [rect.left, rect.top, rect.right, rect.bottom],
        panelVisible: bounds.width > 0 && bounds.height > 0 && bounds.top >= 0
            && bounds.left >= 0 && bounds.right <= innerWidth && bounds.bottom <= innerHeight,
        dismissed: !document.querySelector('.ais-overlay')
    };
}())
"""


def main():
    from PyQt5.QtCore import QTimer, QUrl, Qt
    from PyQt5.QtWebEngineWidgets import QWebEngineView
    from PyQt5.QtWidgets import QApplication

    app = QApplication([])
    view = QWebEngineView()
    view.setAttribute(Qt.WA_DontShowOnScreen)
    view.resize(1280, 1009)
    view.show()
    view.setHtml(FIXTURE, QUrl.fromLocalFile(str(WEB / "popup-test.html")))

    def check_popup():
        view.page().runJavaScript(CHECK_POPUP, verify)

    def verify(result):
        if result is None:
            QTimer.singleShot(100, check_popup)
            return
        print(result, flush=True)
        if (result.get("insetSupported") is False
                and result["viewport"] == [0, 0, 1280, 1009]
                and result["overlay"] == result["viewport"]
                and result["panelVisible"] and result["dismissed"]):
            app.quit()
        else:
            app.exit(1)

    def timeout():
        print("Timed out waiting for the AI Search launcher", file=sys.stderr)
        app.exit(1)

    QTimer.singleShot(100, check_popup)
    QTimer.singleShot(10000, timeout)
    return app.exec()


if __name__ == "__main__":
    sys.exit(main())
