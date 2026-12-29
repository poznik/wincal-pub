"""Синтетические встречи. Запись команд WebView вместо перехода по ссылке."""
import unittest

from playwright.sync_api import expect

if __package__:
    from . import test_day as day
else:
    import test_day as day


DOC = dict(url="https://docs.example.org/agenda.pdf?key=private-value", domain="docs.example.org")
ZOOM = dict(url="https://team.zoom.us/j/987654321?pwd=private-value&code=a%2Bb", domain="team.zoom.us", service="Zoom")
MEET = dict(url="https://meet.google.com/abc-defg-hij", domain="meet.google.com", service="Google Meet")


def meeting(*links, **fields):
    join = next((link["url"] for link in links if link.get("service")), None)
    return dict(day.MEETING, joinUrl=join, links=links, **fields)


class JoinTests(unittest.TestCase):
    # Общая страница с фиксированным временем без повторного запуска тестов DayTests.
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    state = day.DayTests.state
    receive = day.DayTests.receive
    sent = day.DayTests.sent

    def test_material_without_conference(self):
        self.state(meeting(DOC))
        expect(self.el(".plan-join")).to_have_count(0)
        self.el("#events .ev").click()
        expect(self.el(".plan-join")).to_have_count(0)
        row = self.el("#insp-body .join-materials .join-row")
        expect(row).to_contain_text("docs.example.org")
        self.assertNotIn("private-value", row.inner_html())
        row.click()
        self.assertEqual([dict(id="a", revision="first", url=DOC["url"])], self.sent("joinMeeting"))
        self.assertFalse(self.sent("openLink"))
        self.state(meeting())
        expect(self.el(".join-materials, .plan-join")).to_have_count(0)

    def test_document_first_and_single_meeting(self):
        self.state(meeting(DOC, ZOOM))
        button = self.el("#day-overview .plan-join")
        expect(button).to_contain_text("Zoom")
        expect(button).to_contain_text("team.zoom.us")
        self.assertNotIn("private-value", button.inner_html())
        button.click()
        self.assertEqual([dict(id="a", revision="first", url=ZOOM["url"])], self.sent("joinMeeting"))
        self.assertFalse(self.sent("openLink"))
        self.assertFalse(self.el("#join-choice").count())

    def test_multiple_services_from_inspector_and_menu(self):
        self.state(meeting(DOC, ZOOM, MEET))
        self.el("#events .ev").click()
        self.el("#event-hero .plan-join").click()
        rows = self.el("#join-choice .join-row")
        expect(rows).to_have_count(2)
        expect(rows.first).to_contain_text("team.zoom.us")
        expect(rows.last).to_contain_text("meet.google.com")
        self.assertNotIn("private-value", self.el("#join-choice").inner_html())
        self.page.keyboard.press("Escape")
        expect(self.el("#join-choice")).to_have_count(0)
        self.el("#events .ev").click(button="right")
        self.el("#event-join").click()
        self.assertFalse(self.sent("joinMeeting"))
        rows.last.click()
        expect(self.el("#join-choice")).to_have_count(0)
        self.assertEqual([dict(id="a", revision="first", url=MEET["url"])], self.sent("joinMeeting"))

    def test_hotkey_choice_is_keyboard_accessible_in_compact_dark_window(self):
        self.page.set_viewport_size(dict(width=490, height=336))
        self.receive("theme", dict(dark=True))
        events = [meeting(ZOOM, subject="Начало <img src='/invalid'>"),
                  meeting(MEET, id="b", revision="second", subject="Другая встреча")]
        self.receive("chooseMeeting", dict(events=events))
        groups = self.el("#join-choice .join-list section")
        expect(groups).to_have_count(2)
        expect(groups.first).to_contain_text("10:00")
        expect(groups.first).to_contain_text("<img")
        expect(self.el("#join-choice img")).to_have_count(0)
        expect(self.el("#join-cancel")).to_be_in_viewport()
        self.el("#join-cancel").click()
        self.assertFalse(self.sent("joinMeeting"))
        self.receive("chooseMeeting", dict(events=events))
        groups.last.locator("button").press("Enter")
        self.assertEqual([dict(id="b", revision="second", url=MEET["url"])], self.sent("joinMeeting"))

    def test_new_snapshot_uses_current_version_and_link(self):
        self.state(meeting(DOC, ZOOM))
        self.el("#events .ev").click()
        self.state(meeting(MEET, revision="second"))
        expect(self.el(".join-materials")).to_have_count(0)
        button = self.el("#event-hero .plan-join")
        expect(button).to_contain_text("Google Meet")
        button.click()
        self.assertEqual([dict(id="a", revision="second", url=MEET["url"])], self.sent("joinMeeting"))

    def test_second_monitor_current_and_upcoming_meetings(self):
        private_room = dict(url="https://video.example.org/team", domain="video.example.org", service="Видеовстреча")
        current = meeting(ZOOM, MEET)
        upcoming = meeting(private_room, id="b", revision="next", startLocal="2026-12-21T10:50")
        self.receive("state", dict(calendars=[day.CALENDAR], events=[current, upcoming],
                                   monitorEvents=[current, upcoming]))
        self.el("[data-view=monitor]").click()
        self.el("#monitor-join-current").click()
        expect(self.el("#join-choice .join-row")).to_have_count(2)
        self.el("#join-choice .join-row").last.click()
        button = self.el("#monitor-join-event")
        self.assertIn("video.example.org", button.get_attribute("title"))
        button.click()
        self.assertEqual([dict(id="a", revision="first", url=MEET["url"]),
                          dict(id="b", revision="next", url=private_room["url"])], self.sent("joinMeeting"))

    def test_privacy_erases_open_choice_and_blocks_hidden_links(self):
        events = [meeting(ZOOM, MEET, subject="Скрытая встреча")]
        self.receive("chooseMeeting", dict(events=events))
        expect(self.el("#join-choice")).to_be_visible()
        self.receive("privacy", dict(mode="busy"))
        expect(self.el("#join-choice")).to_have_count(0)
        self.receive("chooseMeeting", dict(events=events))
        self.state(*events)
        expect(self.el(".plan-join, #join-choice")).to_have_count(0)
        self.assertNotIn("team.zoom.us", self.el("body").inner_html())
        self.receive("privacy", dict(mode="personal"))
        self.receive("chooseMeeting", dict(events=[dict(events[0], masked=True),
                                                   dict(events[0], calendarId=day.HOME["id"])]))
        expect(self.el("#join-choice")).to_have_count(0)
        self.state(meeting(MEET))
        self.el("#day-overview .plan-join").click()
        self.assertEqual([dict(id="a", revision="first", url=MEET["url"])], self.sent("joinMeeting"))

    def test_choice_closes_when_server_hides_event_or_replaces_room(self):
        self.receive("privacy", dict(mode="personal"))
        item = meeting(ZOOM, MEET, subject="Скрытая встреча")
        self.receive("chooseMeeting", dict(events=[item]))
        self.receive("state", dict(calendars=[day.CALENDAR], events=[], monitorEvents=[item]))
        expect(self.el("#join-choice")).to_be_visible()
        self.state(dict(item, masked=True))
        expect(self.el("#join-choice")).to_have_count(0)
        self.assertNotIn("Скрытая встреча", self.el("body").inner_html())
        self.state(item)
        self.el("#day-overview .plan-join").click()
        self.state(meeting(MEET, revision="second"))
        expect(self.el("#join-choice")).to_have_count(0)
        self.assertFalse(self.sent("joinMeeting"))

    def test_invalid_links_do_not_fall_back_to_legacy_join_url(self):
        self.state(meeting(dict(url="javascript:void(0)", service="Bad"),
                           dict(url="https://user:pass@example.org/room", service="Bad")))
        expect(self.el(".plan-join")).to_have_count(0)
        self.assertFalse(self.sent("openLink"))
        self.assertFalse(self.sent("joinMeeting"))


if __name__ == "__main__":
    unittest.main()
