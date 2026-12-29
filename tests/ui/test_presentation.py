"""Настройки видеовстреч и сохранность локального черновика."""
import unittest

from playwright.sync_api import expect

import test_day as day


class PresentationTests(unittest.TestCase):
    setUpClass = classmethod(day.DayTests.setUpClass.__func__)
    setUp = day.DayTests.setUp
    tearDown = day.DayTests.tearDown
    receive = day.DayTests.receive
    state = day.DayTests.state
    sent = day.DayTests.sent

    def open_settings(self):
        self.receive("meetingSettings", dict(domains=["video.example.org"], joinHotkey=False, privacyHotkey=True))
        self.receive("accounts", {})
        self.el(".settings-nav [data-section=meeting]").click()

    def test_domain_list_error_correction_and_shortcuts(self):
        self.page.set_viewport_size(dict(width=983, height=510))
        self.open_settings()
        expect(self.el("#key-join")).to_contain_text("недоступно")
        expect(self.el("#key-privacy")).not_to_contain_text("недоступно")
        domains, button = self.el("#meeting-domains"), self.el("#save-domains")
        expect(domains).to_have_value("video.example.org")
        expect(button).to_be_disabled()
        domains.fill("https://video.example.org/")
        button.click()
        self.receive("meetingSettings", dict(domains=["video.example.org"], error="Нужен домен"))
        expect(self.el("#meeting-result")).to_contain_text("Нужен домен")
        expect(domains).to_have_value("https://video.example.org/")
        domains.fill("Contact.example.org")
        domains.press("Enter")
        self.page.keyboard.insert_text(" call.example.org ; ")
        button.click()
        self.assertEqual(dict(domains=["Contact.example.org", "call.example.org"]), self.sent("saveMeetingDomains")[-1])
        self.assertFalse(self.sent("saveAccounts"))
        self.receive("meetingSettings", dict(domains=["contact.example.org", "call.example.org"], saved=True))
        expect(domains).to_have_value("contact.example.org\ncall.example.org")
        expect(button).to_be_disabled()
        expect(self.el("#meeting-result")).to_contain_text("сохранены")

    def test_privacy_keeps_unsaved_domains_only_for_same_session(self):
        self.open_settings()
        domains = self.el("#meeting-domains")
        domains.fill("new.example.org")
        self.receive("privacy", dict(mode="busy"))
        expect(domains).to_have_value("")
        self.receive("privacy", dict(mode="maximum"))
        self.receive("privacy", dict(mode="normal"))
        self.receive("meetingSettings", dict(domains=["video.example.org"]))
        self.state(day.MEETING)
        expect(domains).to_have_value("new.example.org")
        self.receive("privacy", dict(mode="busy"))
        self.receive("resetSession", {})
        self.receive("privacy", dict(mode="normal"))
        self.open_settings()
        expect(domains).to_have_value("video.example.org")
        self.assertFalse(self.sent("saveMeetingDomains"))
