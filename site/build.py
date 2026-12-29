# /// script
# requires-python = ">=3.11"
# dependencies = ["Markdown==3.11"]
# ///
"""Собирает три статические страницы из публичных материалов WinCal."""

from html import escape
from pathlib import Path
from string import Template
import xml.etree.ElementTree as ET

from markdown import Markdown

SITE = Path(__file__).resolve().parent
REPO = SITE.parent
OUT = REPO / "artifacts/site/wincal"
HOME = "https://lab.poznik.ru/wincal/"
GITHUB = "https://github.com/poznik/wincal-pub"
URLS = {"home": HOME, "privacy": HOME + "privacy/", "terms": HOME + "terms/"}
LINKS = {GITHUB: HOME, "PRIVACY.md": URLS["privacy"], "TERMS.md": URLS["terms"]}
DESCRIPTIONS = {
    "home": "Календарь для Windows. Расписание, поиск свободного времени и напоминания. Как WinCal использует данные Google Календаря.",
    "privacy": "Какие данные WinCal получает из календарей, где они хранятся и как отозвать доступ и удалить данные.",
    "terms": "Условия использования WinCal, лицензии, подключение календарей, синхронизация и поддержка.",
}


def template(name):
    return Template((SITE / name).read_text(encoding="utf-8"))


def web_link(href):
    if href in LINKS:
        return LINKS[href]
    if href.startswith("https://"):
        return href
    path = (REPO / href).resolve()
    if not path.is_relative_to(REPO) or not path.is_file():
        raise ValueError(f"Недоступная ссылка в документе — {href}")
    return f"{GITHUB}/blob/main/{href}"


def document(name):
    source = (REPO / f"{name.upper()}.md").read_text(encoding="utf-8")
    heading, meta, text = source.split("\n\n", 2)
    title = heading.removeprefix("# ")
    date = meta.split(" · ", 1)[0]
    html = Markdown(extensions=["tables"]).convert(text)
    article = ET.fromstring(f"<article>{html}</article>")
    for link in article.iter("a"):
        link.set("href", web_link(link.attrib["href"]))

    toc = ET.Element("nav", {"aria-label": "Разделы документа"})
    for i, section in enumerate(article.findall("h2"), 1):
        anchor = f"section-{i}"
        section.set("id", anchor)
        ET.SubElement(toc, "a", href=f"#{anchor}").text = "".join(section.itertext())
    for table in article.iter("table"):
        labels = [th.text for th in table.findall("./thead/tr/th")]
        for row in table.findall("./tbody/tr"):
            for cell, label in zip(row.findall("td"), labels, strict=True):
                cell.set("data-label", label)
    nav = ET.tostring(toc, encoding="unicode", method="html")
    body = ET.tostring(article, encoding="unicode", method="html")
    return title, (
        f'<div class="heading"><h1>{escape(title)}</h1><p>{escape(date)}</p></div>'
        f'<div class="doc"><aside>{nav}</aside>{body}</div>'
    )


def main():
    page = template("page.html")
    for name, url in URLS.items():
        if name == "home":
            title = "WinCal — календарь для Windows"
            body = template("home.html").substitute(**URLS, github=GITHUB)
        else:
            title, body = document(name)
        current = ' aria-current="page"'
        html = page.substitute(
            **URLS, github=GITHUB, title=escape(title), description=DESCRIPTIONS[name],
            canonical=url, body=body, on_privacy=current if name == "privacy" else "",
            on_terms=current if name == "terms" else "",
        )
        folder = OUT / url.removeprefix(HOME)
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "index.html").write_text(html, encoding="utf-8", newline="\n")
    for asset in (SITE / "main.css", REPO / "assets/app.ico", REPO / "docs/images/day.png"):
        (OUT / asset.name).write_bytes(asset.read_bytes())
    expected = {"index.html", "privacy/index.html", "terms/index.html", "main.css", "app.ico", "day.png"}
    actual = {f.relative_to(OUT).as_posix() for f in OUT.rglob("*") if f.is_file()}
    if actual != expected:
        raise ValueError(f"Проверьте состав каталога сайта — {actual ^ expected}")


if __name__ == "__main__":
    main()
