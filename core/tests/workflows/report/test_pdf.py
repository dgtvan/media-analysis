import pytest
from PIL import Image

from media_analysis.engine.errors import MediaAnalysisError
from media_analysis.engine.settings import Settings
from media_analysis.engine.workflow import Cache, RunContext
from media_analysis.workflows.report import pdf
from media_analysis.workflows.report.workflow import ReportWorkflow

REPORT = """# Weekly call: họp tuần

> **Processing type:** General — see [Template fit](#template-fit)

| Who | What |
|---|---|
| Me | Deploy to <env> |

![Diagram](reference/frames/v_00-01-15.jpg)

*Diagram — v.mp4 at 00:01:15* · [text in frame](reference/text/v_00-01-15.md)

See [the docs](https://example.com/a), [a frame](reference/frames/v_00-01-15.jpg) and ![x](../secret.jpg).
"""


@pytest.fixture
def report(tmp_path):
    folder = tmp_path / "Call 1 é"
    (folder / "reference/frames").mkdir(parents=True)
    Image.new("RGB", (320, 180), "navy").save(folder / "reference/frames/v_00-01-15.jpg")
    Image.new("RGB", (8, 8)).save(tmp_path / "secret.jpg")
    path = folder / "report.md"
    path.write_text(REPORT, encoding="utf-8")
    return path


def stage():
    workflow = ReportWorkflow(Settings(stats_file=None))
    return lambda folder: pdf.PdfStage(RunContext(workflow, Cache(folder / ".cache"), None))


def test_html_keeps_only_what_works_without_the_folder(report):
    page = pdf.report_html(report.read_text(encoding="utf-8"), report.parent)
    assert "<title>Weekly call: họp tuần</title>" in page
    assert "<table>" in page and "Deploy to &lt;env&gt;" in page
    assert page.count("<img") == 1 and (report.parent / "reference/frames/v_00-01-15.jpg").as_uri() in page
    assert page.count("<a ") == page.count("</a>") == 1 and 'href="https://example.com/a"' in page
    assert "a frame" in page and "text in frame" not in page and "secret" not in page


def test_no_browser_is_a_warning_and_removes_the_old_pdf(report, monkeypatch):
    def none():
        raise MediaAnalysisError("no browser")
    monkeypatch.setattr(pdf, "find_browser", none)
    old = report.with_name("report.pdf")
    old.write_bytes(b"old")
    path, warnings = stage()(report.parent).run(report)
    assert path is None and "no browser" in warnings[0]
    assert not old.exists() and report.exists()


def test_prints_a_pdf(report):
    try:
        pdf.find_browser()
    except MediaAnalysisError:
        pytest.skip("no Chromium browser installed")
    path, warnings = stage()(report.parent).run(report)
    assert warnings == [] and path == report.with_name("report.pdf")
    data = path.read_bytes()
    assert data.startswith(b"%PDF-") and b"/Image" in data and b"file:///" not in data
