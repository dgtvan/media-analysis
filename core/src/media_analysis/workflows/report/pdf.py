"""Stage 'pdf': writes report.pdf next to report.md, one self-contained file to share.

Markdown → HTML (markdown-it) → PDF, printed by an installed Chromium browser (Edge on Windows) in headless mode.
"""

from __future__ import annotations

import html
import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path
from urllib.parse import unquote

from markdown_it import MarkdownIt
from markdown_it.token import Token

from media_analysis.engine.errors import MediaAnalysisError
from media_analysis.engine.workflow import Stage

PDF_NAME = "report.pdf"
_NO_WINDOW = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
_TIMEOUT_SECONDS = 180  # the app may run the whole analysis at the lowest priority on a quarter of the CPU
_FRAME_TEXT_LINK = re.compile(r" · \[text in frame\]\(reference/text/[^)]*\)")
_SHAREABLE_LINK = re.compile(r"(https?://|mailto:)", re.IGNORECASE)

_CSS = """
@page { size: A4; margin: 18mm 16mm; @bottom-right { content: counter(page) " / " counter(pages); font: 8pt "Segoe UI", sans-serif; color: #777; } }
body { font: 10.5pt/1.5 "Segoe UI", "Helvetica Neue", "Noto Sans", Arial, sans-serif; color: #1f2328; margin: 0; overflow-wrap: anywhere; }
h1, h2, h3, h4 { line-height: 1.25; margin: 1.3em 0 .5em; break-after: avoid; }
h1 { font-size: 19pt; margin-top: 0; }
h2 { font-size: 14.5pt; border-bottom: 1px solid #d0d7de; padding-bottom: .2em; }
h3 { font-size: 12pt; }
h4 { font-size: 10.5pt; }
blockquote { margin: 1em 0; padding: .1em 1em; border-left: 3px solid #d0d7de; color: #57606a; }
table { border-collapse: collapse; width: 100%; margin: 1em 0; }
th, td { border: 1px solid #d0d7de; padding: .35em .6em; text-align: left; vertical-align: top; overflow-wrap: break-word; }
th { background: #f6f8fa; }
tr { break-inside: avoid; }
img { display: block; max-width: 100%; max-height: 200mm; border: 1px solid #d0d7de; }
p:has(> img) { break-inside: avoid; break-after: avoid; }
code, pre { font-family: Consolas, Menlo, monospace; font-size: .9em; background: #f6f8fa; }
code { padding: .1em .3em; }
pre { padding: .8em; white-space: pre-wrap; }
pre code { padding: 0; }
a { color: #0969da; text-decoration: none; }
"""


class PdfStage(Stage):
    name = "pdf"

    def run(self, report_path: Path) -> tuple[Path | None, list[str]]:
        """The PDF's path, or None with a warning: the report itself is done, so a missing PDF never fails the run."""
        self.rep.started("converting the report to PDF")
        pdf_path = report_path.with_name(PDF_NAME)
        try:
            write_pdf(report_path, pdf_path)
        except (MediaAnalysisError, OSError) as e:
            warning = f"The report was written, but not its PDF: {e}"
            self.rep.warning(warning)
            self.rep.done("no PDF")
            return None, [warning]
        self.rep.done(str(pdf_path))
        return pdf_path, []


def write_pdf(report_path: Path, pdf_path: Path) -> None:
    # Removed first, so a failure never leaves the PDF of an earlier report beside the new one.
    try:
        pdf_path.unlink(missing_ok=True)
    except PermissionError:
        raise MediaAnalysisError(
            f"{pdf_path.name} from an earlier run is open in another program. Close it and analyse again."
        ) from None
    browser = find_browser()
    with tempfile.TemporaryDirectory(prefix="media-analysis-pdf-", ignore_cleanup_errors=True) as tmp:
        work = Path(tmp)
        page, printed, log = work / "report.html", work / PDF_NAME, work / "browser.log"
        page.write_text(report_html(report_path.read_text(encoding="utf-8"), report_path.parent), encoding="utf-8")
        args = [
            browser, "--headless=new", "--disable-gpu", "--disable-extensions", "--no-first-run",
            "--no-default-browser-check", f"--user-data-dir={work / 'profile'}", "--no-pdf-header-footer",
            f"--print-to-pdf={printed}", page.as_uri(),
        ]
        # Output goes to a file: helper processes can outlive the browser and would keep a pipe open.
        with log.open("wb") as out:
            try:
                code = subprocess.run(
                    args, stdin=subprocess.DEVNULL, stdout=out, stderr=out, timeout=_TIMEOUT_SECONDS,
                    creationflags=_NO_WINDOW,
                ).returncode
            except subprocess.TimeoutExpired:
                raise MediaAnalysisError(
                    f"{Path(browser).name} didn't finish printing within {_TIMEOUT_SECONDS} seconds."
                ) from None
        if code != 0 or not printed.exists() or printed.stat().st_size == 0:
            detail = " | ".join(log.read_text(encoding="utf-8", errors="replace").strip().splitlines()[-3:])
            raise MediaAnalysisError(f"{Path(browser).name} couldn't print it (exit code {code}). {detail}".rstrip())
        shutil.copyfile(printed, pdf_path)


def find_browser() -> str:
    """An installed Chromium browser: Edge or Chrome in their install folders, then PATH."""
    if sys.platform == "win32":
        roots = [os.environ.get(v) for v in ("ProgramFiles(x86)", "ProgramFiles", "LOCALAPPDATA")]
        installed = [
            Path(root) / exe
            for exe in (r"Microsoft\Edge\Application\msedge.exe", r"Google\Chrome\Application\chrome.exe")
            for root in roots if root
        ]
    elif sys.platform == "darwin":
        installed = [
            Path("/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"),
            Path("/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"),
        ]
    else:
        installed = []
    for path in installed:
        if path.exists():
            return str(path)
    for name in ("msedge", "microsoft-edge", "google-chrome", "chrome", "chromium", "chromium-browser"):
        if found := shutil.which(name):
            return found
    raise MediaAnalysisError("no Microsoft Edge, Chrome or Chromium was found to make it with.")


def report_html(markdown: str, folder: Path) -> str:
    """The report as one HTML page. The PDF is shared without its folder, so links to local files become plain text
    (a browser would also turn them into absolute paths on this computer), and only the report's own images load."""
    # Raw HTML stays off: reports contain placeholders such as <env>, which must show as text.
    md = MarkdownIt("commonmark", {"html": False}).enable(["table", "strikethrough"])
    tokens = md.parse(_FRAME_TEXT_LINK.sub("", markdown))
    title = next((tokens[i + 1].content for i, t in enumerate(tokens) if t.type == "heading_open"), "Report")
    for token in tokens:
        if token.children:
            token.children = _shareable(token.children, folder.resolve())
    body = md.renderer.render(tokens, md.options, {})
    return (
        f'<!DOCTYPE html>\n<html><head><meta charset="utf-8"><title>{html.escape(title)}</title>'
        f"<style>{_CSS}</style></head>\n<body>\n{body}</body></html>\n"
    )


def _shareable(tokens: list[Token], folder: Path) -> list[Token]:
    kept: list[Token] = []
    keep_link = True
    for token in tokens:
        if token.type == "link_open":  # links don't nest in Markdown
            keep_link = bool(_SHAREABLE_LINK.match(str(token.attrs.get("href", ""))))
        if token.type in ("link_open", "link_close") and not keep_link:
            continue
        if token.type == "image":
            path = (folder / unquote(str(token.attrs.get("src", "")))).resolve()
            if not (path.is_relative_to(folder) and path.is_file()):
                kept.append(Token("text", "", 0, content=token.content))
                continue
            token.attrs["src"] = path.as_uri()
        kept.append(token)
    return kept
