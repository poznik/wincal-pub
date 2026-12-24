"""Скриншоты для README. Локальная страница, отдельный браузер без сети, вымышленные данные."""
from datetime import datetime
from pathlib import Path

from playwright.sync_api import sync_playwright


ROOT = Path(__file__).resolve().parents[1]
PAGE = ROOT / "src/WinCal/bin/Release/net10.0-windows10.0.19041.0/wwwroot/index.html"
OUTPUT = ROOT / "docs/images"
DAY = "2026-05-20"
NOW = datetime.fromisoformat(f"{DAY}T10:18:00+00:00")
CALENDARS = [
    dict(id="work", group="Exchange", name="Работа", color="#2583eb"),
    dict(id="personal", group="iCloud", name="Личное", color="#1baa77"),
    dict(id="study", group="iCloud", name="Учёба", color="#a16ae8"),
]


def event(calendar, start, end, subject, *, day=DAY, response="accepted", **details):
    return dict(id=f"{calendar}-{day}-{start}", calendarId=calendar, subject=subject,
                startLocal=f"{day}T{start}:00", endLocal=f"{day}T{end}:00",
                response=response, **details)


EVENTS = [
    event("personal", "08:00", "08:45", "Пробежка в парке", recurring=True),
    event("work", "09:00", "09:30", "План на день", recurring=True),
    event("study", "09:15", "10:00", "Практикум по типографике"),
    event("work", "10:30", "11:30", "Обсуждение макетов", location="Переговорная «Маяк»",
          body="Выбрать обложку для летнего каталога и согласовать палитру.", reminders=[15]),
    event("work", "11:45", "12:30", "Подготовка презентации"),
    event("personal", "12:30", "13:30", "Обед с друзьями", location="Кафе «Сад»"),
    event("work", "13:45", "15:00", "Планирование выпуска", recurring=True),
    event("study", "14:30", "15:30", "Вебинар по иллюстрации"),
    event("work", "16:00", "16:45", "Демонстрация прототипа"),
    event("personal", "16:30", "17:00", "Забрать заказ"),
    event("study", "17:30", "18:45", "Курс фотографии", location="Студия «Свет»"),
    event("personal", "19:00", "20:00", "Велопрогулка"),
]


def main():
    if not PAGE.exists():
        raise SystemExit("Сначала соберите проект командой dotnet build WinCal.slnx -c Release")
    OUTPUT.mkdir(parents=True, exist_ok=True)
    with sync_playwright() as pw:
        browser = pw.chromium.launch()
        page = browser.new_page(offline=True, locale="ru-RU", timezone_id="UTC",
                                viewport={"width": 1420, "height": 1030})
        page.clock.set_fixed_time(NOW)
        page.add_init_script("""
            window.chrome = window.chrome || {};
            window.chrome.webview = {
                postMessage() {},
                addEventListener(type, fn) {
                    window.receive = (type, payload) => fn({data: {type, payload}});
                }
            };
        """)
        page.goto(PAGE.as_uri())

        def receive(kind, data):
            page.evaluate("([k, d]) => receive(k, d)", [kind, data])

        def capture(name):
            page.mouse.move(2, 2)
            page.evaluate("document.fonts.ready")
            page.evaluate("new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))")
            page.screenshot(path=OUTPUT / f"{name}.png", animations="disabled")

        receive("theme", dict(dark=False))
        receive("settings", dict(zoom=1.05, orderByCalendar=True, calendarOrder=[c["id"] for c in CALENDARS]))
        receive("state", dict(calendars=CALENDARS, events=EVENTS, shownDate=DAY))
        receive("syncStatus", dict(sources=[dict(group=g, lastSuccessUtc=NOW.isoformat())
                                           for g in ("Exchange", "iCloud")]))
        page.locator("#events .ev").first.wait_for()
        page.locator("#scroller").evaluate("s => s.scrollTop = 7.75 * HOUR")
        capture("day")

        # Планирование ещё идёт, а до вебинара семь минут.
        monitor_now = NOW.replace(hour=14, minute=23)
        page.clock.set_fixed_time(monitor_now)
        tomorrow = [
            event("work", "09:00", "09:30", "План на день", day="2026-05-21"),
            event("work", "11:00", "11:45", "Встреча с редакцией", day="2026-05-21", response="noreply"),
        ]
        receive("state", dict(calendars=CALENDARS, events=EVENTS, shownDate=DAY, monitorEvents=EVENTS + tomorrow))
        receive("syncStatus", dict(sources=[dict(group=g, lastSuccessUtc=monitor_now.isoformat())
                                           for g in ("Exchange", "iCloud")]))
        page.set_viewport_size({"width": 1800, "height": 1150})
        page.locator("[data-view=monitor]").click()
        receive("theme", dict(dark=True))
        page.locator('#monitor-strip[data-phase="soon"] #monitor-progress').wait_for(timeout=3000)
        capture("monitor")

        page.set_viewport_size({"width": 1420, "height": 1030})
        receive("theme", dict(dark=False))
        page.locator("[data-view=year]").click()
        capture("year")
        browser.close()


if __name__ == "__main__":
    main()
