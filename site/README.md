# Страницы WinCal

[Главная](https://lab.poznik.ru/wincal/), [политика конфиденциальности](https://lab.poznik.ru/wincal/privacy/) и [условия использования](https://lab.poznik.ru/wincal/terms/) доступны без входа и JavaScript. Эти адреса указаны в Google Auth Platform. По ним для всех посетителей доступна английская версия, [русская версия](https://lab.poznik.ru/wincal/ru/) открывается по ссылке «Русский» в шапке.

При обновлении правьте обе версии одновременно. Содержание главной берётся из [home.en.html](home.en.html) и [home.html](home.html), документов — из [privacy.en.md](privacy.en.md), [terms.en.md](terms.en.md), [PRIVACY.md](../PRIVACY.md) и [TERMS.md](../TERMS.md). Дата редакции находится под заголовком.

Сборка и просмотр из корня репозитория в PowerShell

```powershell
uv run --script site/build.py
python -m http.server 8765 --bind 127.0.0.1 --directory artifacts/site
```

Откройте [главную](http://127.0.0.1:8765/wincal/), [политику](http://127.0.0.1:8765/wincal/privacy/) и [условия](http://127.0.0.1:8765/wincal/terms/). В меню намеренно указаны полные публичные адреса для совпадения с формой Google. Проверьте оглавления, таблицы и ссылки на узком экране.

Для публикации нужен только каталог `artifacts/site/wincal/` с шестью HTML-страницами, таблицей стилей, значком и демонстрационным снимком. Проверьте, что заголовок H1 на обеих главных страницах содержит только WinCal и что переключатель языка на каждой странице открывает тот же документ в переводе.
