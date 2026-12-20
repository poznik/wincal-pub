using System.Runtime.CompilerServices;

// Тесты проверяют разбор данных источников — он внутренний по своей природе,
// выносить его в открытое API ради тестов незачем.
[assembly: InternalsVisibleTo("WinCal.Core.Tests")]
