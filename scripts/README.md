# Perl scripting

Переносимый пакет содержит Perl runtime. Пользовательский скрипт создаётся при первом запуске по адресу:

%AppData%\OpenMUD\scripts\main.pl

Пример API находится в example.pl.

Поддерживаемые события: on_message, on_input, on_connected, on_disconnected, on_gmcp, on_command, on_timer.

Функции: mud_send(session_id, text), mud_echo(session_id, text), mud_log(text), mud_timer(seconds, session_id, payload), mud_alias(regex, replacement).

Perl работает в отдельном постоянном процессе. Ошибка скрипта не должна останавливать сетевые сессии или интерфейс.
