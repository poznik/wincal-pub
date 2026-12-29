# /// script
# requires-python = ">=3.11"
# dependencies = ["Markdown==3.11"]
# ///
"""Собирает публичные страницы WinCal на английском и русском языках."""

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
URLS = {
    lang: {"home": base, "privacy": base + "privacy/", "terms": base + "terms/"}
    for lang, base in (("en", HOME), ("ru", HOME + "ru/"))
}
LABELS = {
    "en": dict(
        title="WinCal — Desktop Calendar for Windows", product="WinCal for Windows",
        skip="Skip to content", menu="Main navigation", project="Project links",
        policy_label="Privacy Policy", terms_label="Terms of Service", sections="Contents",
        switch_label="Русский", source="WinCal on GitHub", support="Support",
    ),
    "ru": dict(
        title="WinCal — календарь для Windows", product="WinCal для Windows",
        skip="К содержанию", menu="Основное меню", project="Ссылки на проект",
        policy_label="Политика конфиденциальности", terms_label="Условия использования",
        sections="Разделы документа", switch_label="English", source="Проект на GitHub",
        support="Поддержка",
    ),
}
DESCRIPTIONS = {
    "en": {
        "home": "WinCal is a Windows desktop calendar for viewing Google Calendar, Exchange and iCloud events, finding free time and getting reminders.",
        "privacy": "How WinCal accesses, uses, shares, protects and retains Google Calendar data, and how to revoke access and delete local data.",
        "terms": "WinCal Terms of Service for using the Windows app, connecting calendar accounts, syncing events and getting support.",
    },
    "ru": {
        "home": "WinCal — календарь для Windows. Расписание, поиск свободного времени и напоминания. Как WinCal использует данные Google Календаря.",
        "privacy": "Какие данные WinCal получает из календарей, где они хранятся и как отозвать доступ и удалить данные.",
        "terms": "Условия использования WinCal, лицензии, подключение календарей, синхронизация и поддержка.",
    },
}


def template(name):
    return Template((SITE / name).read_text(encoding="utf-8"))


def web_link(href, lang):
    pages = {GITHUB: "home", "PRIVACY.md": "privacy", "TERMS.md": "terms"}
    if href in pages:
        return URLS[lang][pages[href]]
    if href.startswith("https://"):
        return href
    path = (REPO / href).resolve()
    if not path.is_relative_to(REPO) or not path.is_file():
        raise ValueError(f"Недоступная ссылка в документе — {href}")
    return f"{GITHUB}/blob/main/{href}"


def document(name, lang):
    path = REPO / f"{name.upper()}.md" if lang == "ru" else SITE / f"{name}.en.md"
    source = path.read_text(encoding="utf-8")
    heading, meta, text = source.split("\n\n", 2)
    title = heading.removeprefix("# ")
    date = meta.split(" · ", 1)[0]
    html = Markdown(extensions=["tables"]).convert(text)
    article = ET.fromstring(f"<article>{html}</article>")
    for link in article.iter("a"):
        link.set("href", web_link(link.attrib["href"], lang))

    toc = ET.Element("nav", {"aria-label": LABELS[lang]["sections"]})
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


def build_language(page, lang):
    alternate = "ru" if lang == "en" else "en"
    labels = LABELS[lang]
    pages = URLS[lang]
    for name, url in pages.items():
        if name == "home":
            title = labels["title"]
            home = template("home.html" if lang == "ru" else "home.en.html")
            body = home.substitute(**pages, github=GITHUB)
        else:
            title, body = document(name, lang)
        current = ' aria-current="page"'
        html = page.substitute(
            {**labels, **pages}, github=GITHUB, title=escape(title),
            description=DESCRIPTIONS[lang][name], lang=lang, alternate=alternate,
            switch=URLS[alternate][name], english=URLS["en"][name], russian=URLS["ru"][name],
            canonical=url, body=body, on_privacy=current if name == "privacy" else "",
            on_terms=current if name == "terms" else "",
        )
        folder = OUT / url.removeprefix(HOME)
        folder.mkdir(parents=True, exist_ok=True)
        (folder / "index.html").write_text(html, encoding="utf-8", newline="\n")


def main():
    page = template("page.html")
    for lang in URLS:
        build_language(page, lang)
    for asset in (SITE / "main.css", REPO / "assets/app.ico", REPO / "docs/images/day.png"):
        (OUT / asset.name).write_bytes(asset.read_bytes())
    expected = {"main.css", "app.ico", "day.png"}
    for pages in URLS.values():
        expected.update(url.removeprefix(HOME) + "index.html" for url in pages.values())
    actual = {f.relative_to(OUT).as_posix() for f in OUT.rglob("*") if f.is_file()}
    if actual != expected:
        raise ValueError(f"Проверьте состав каталога сайта — {actual ^ expected}")


if __name__ == "__main__":
    main()
