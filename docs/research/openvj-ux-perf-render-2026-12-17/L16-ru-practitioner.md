# L16 — Практикующие пользователи (RU/UA + EN-баланс): производительность, запись, дрейф, виртуальная камера

Дата: 2026-12-17. Метод: обязательные `websearch` русскими запросами (Resolume/VDMX производительность, ffmpeg NVENC, дрейф аудио/видео, NV12, OBS virtual camera Windows 11, VJ на слабом железе/Intel UHD, прямая трансляция/микширование, украинский вариант запроса) + `webfetch` **только distinct OPEN**. Успешно открыто: **22**. Попытки, не вошедшие в счёт (fetch error, в таблицах не цитируются как открытые): VIAVISION RU (`manual.viavision.pro`), docs-python.ru (ffmpeg-синхронизация), r.streamvi.io (перегрузка кодировщика), Reddit r/resolume (чёрный preview на гига), Medium (render vs display). Их сниппеты из поиска использованы только как наводка, не как доказательство.

Языковые теги: `[RU]` русский оригинал, `[UA]` украинский, `[EN]` английский (баланс), `[RU-host/EN-body]` страница под `/ru/`, но тело английское (OBS KB).

## 1. Таблица источников (22 открытых)

| ID | Lang | Источник (открыт) | Тип / покрытие |
|---|---|---|---|
| S01 | RU | Habr, «Я написал программу для записи экрана, которой не нужен мощный ПК» — https://habr.com/ru/articles/1076070/ | Практик на Intel UHD, OBS «задыхается», лёгкий рекордер на ffmpeg |
| S02 | RU | Habr, «HVENC и Anime4K» — https://habr.com/ru/articles/895076/ | ffmpeg NVENC-команда: `-preset p7 -rc vbr -cq 18 -b_ref_mode middle` |
| S03 | RU | Habr/RUTUBE, «Сравнение технологий аппаратного транскодирования» — https://habr.com/ru/companies/habr_rutube/articles/965288/ | NVENC vs QSV vs x264 по VMAF/BD-BR, `-fps_mode passthrough`, пресеты p4 |
| S04 | RU | Habr/RUVDS, «Аппаратное кодирование HEVC в FFmpeg» — https://habr.com/ru/companies/ruvds/articles/848412/ | NVENC p1–p7, RC CBR/VBR/CQP, `b_ref_mode each`, QSV без нормального CQP |
| S05 | RU | ROSA Forum, «ffmpeg и рассинхронизация звука» — https://forum.rosa.ru/viewtopic.php?t=11709 | Живой трекер дрейфа при захвате экрана: порядок входов, размеры очередей |
| S06 | RU | linux.org.ru, «рассинхрон видео и аудио в ffmpeg» — https://www.linux.org.ru/forum/multimedia/17299413 | Классика: позиция `-r` до/после `-i` ломает длительность |
| S07 | RU | FakeCam RU, «OBS Virtual Camera: как включить…» — https://www.fakecam.net/ru/articles/obs-virtual-camera | Полный RU-гайд: DirectShow vs Media Foundation, порядок запуска, `virtualcam-install.bat` |
| S08 | RU | Microsoft Q&A RU, «Не работает виртуальная камера» — https://learn.microsoft.com/ru-ru/answers/questions/4311616/question-4311616 | Симптом: приложения вылетают при запуске vcam; ответ поддержки пустоват |
| S09 | RU | HowTo MediaDoma RU, «Виртуальная камера OBS не видна в Zoom и Teams» — https://howto.mediadoma.com/ru/vyrtualnaya-kamera-obs-ne-vydna-v-zoom-y-teams-kak-vklyuchyt-y-nastroyt | RU-инструкция Win11 26H2/OBS 33: сначала Start, потом выбор в приложении |
| S10 | RU | Yandex Cloud Docs RU, «Рекомендации по настройке OBS Studio» — https://yandex.cloud/ru/docs/video/operations/streams/obs-config-help | RU-preset стрима: x264, CBR, key≠0 (`1 s`), `veryfast`, битрейт ≤ upload/1.5 |
| S11 | RU-host/EN-body | OBS KB RU-mirror, Encoding Performance Troubleshooting — https://obsproject.com/ru/kb/encoding-performance-troubleshooting | GPU-overload: простые сцены, лимит FPS, запуск от администратора |
| S12 | RU-host/EN-body | OBS KB RU-mirror, Advanced Recording Settings — https://obsproject.com/ru/kb/advanced-recording-settings-guide | NVENC CQP 16–23, P5, keyframe 2; QSV ICQ/TU4 |
| S13 | RU | DOR RU, «NVENC или x264» (и парная статья про 100% CPU в поиске) — https://clip.dor.gg/ru/blog/nvenc-vs-x264 | RU-объяснение выбора кодера + боль «выбирать самому — уже барьер» |
| S14 | RU | Ноутбуковая RU, «Как оптимизировать ноутбук для игр» — https://noutbukovaya.ru/news/kak-optimizirovat-noutbuk-dlya-igr | Диагностика ноутбука: активный GPU, питание, 1% low, троттлинг после прогрева |
| S15 | EN | VJ Academy, «Resolume Lagging? How to Fix Dropped Frames» (плейбук «doors in an hour») — https://vjacademy.info/learn/resolume-lag-fix | Show-postmortem/чек-лист: кодек DXV, Optimus, байпас слоёв, рестарт между сетами |
| S16 | EN | Resolume Support, «NVIDIA Optimus workaround» — https://resolume.com/support/en/optimus-workaround | Официально: профиль Total War: Arena ломает `Arena.exe` |
| S17 | EN | Resolume Support, «Live Streaming with Resolume & OBS Studio» — https://www.resolume.com/support/en/streaming | Прямой стриминг из Resolume невозможен: NDI→OBS, vcam через NDI Virtual Input |
| S18 | EN | GitHub obs-studio #13439, Win11 22H2+ vcam не виден — https://github.com/obsproject/obs-studio/issues/13439 | DirectShow ≠ Media Foundation; перенос в MF «pretty low priority» |
| S19 | EN | SoundBridge, «Fix Frame Rate Mismatch Audio Drift» — https://www.soundbridge.io/frame-rate-mismatch-audio-drift | VFR→CFR, `r_frame_rate` vs `avg_frame_rate`, проверка в начале/середине/конце |
| S20 | EN | FFmpeg Micro, «Audio Out of Sync Isn't the Codec. It's the Frame Rate» — https://www.ffmpeg-micro.com/blog/ffmpeg-audio-out-of-sync-isn-t-the-codec-it-s-the-frame-rate | `-r` до `-i` повторно интерпретирует; фикс `-fps_mode cfr` + `aresample=async=1000` |
| S21 | EN | Spout Discourse (show-репорт), дропы при смене сцен TouchDesigner→Resolume — https://spout.discourse.group/t/frame-drops-and-gpu-usage-dip-when-switching-scenes-in-resolume-via-spout-from-touchdesigner/576 | Threaded Optimization, Windows graphics preference |
| S22 | EN (код) | OBS `virtualcam.c` (master) — https://raw.githubusercontent.com/obsproject/obs-studio/master/plugins/win-dshow/virtualcam.c | NV12-доказательство из первоисточника: `VIDEO_FORMAT_NV12` |

## 2. Находки (цитата RU + перевод; EN — с переводом)

### 2.1 Сценарий «OBS не тянет на слабом железе» — главная RU-боль

- S01: «*OBS идеален, если у тебя хороший ПК. А если нет… это не вина OBS — он решает другие задачи. Но для слабого железа нужен другой инструмент*» + тест на «*Intel Core i3-1005G1 … Intel UHD Graphics*», настройки «*1280x720@30fps*» у обеих программ. / “OBS is ideal if you have a good PC… for weak hardware you need a different tool” — tested on i3-1005G1 + Intel UHD at 720p30.
- S01 также: «*В принципе, любой рекордер жрёт кадры, это неизбежно*» / “Any recorder eats frames; unavoidable”. Вывод практика: лёгкость > полнота сцен (оверлеи вместо редактора сцен).
- S11 (EN-body): «*every source requires some amount of resources… Most sources will also require some resources even if they aren't visible*» / “каждый источник стоит ресурсов, даже невидимый”. Это прямая параллель к правилу Resolume «байпас, а не opacity 0%» (S15).

### 2.2 Не тот GPU на ноутбуке (Optimus) + троттлинг — вторая по частоте

- S16: «*Does Resolume drop FPS a lot when you send output to an external display from your laptop?*» … «*The source of the issue seems to be the Total War: Arena preset… Arena.exe*» / причина — готовый профиль игрыTotal War: Arena с тем же именем exe. Лечение: пресет Resolume ≥7.0.5 или ручной фикс в NVIDIA Inspector; быстрый способ площадки: «*make the external screen… primary… starting Resolume, and moving the Resolume GUI to the built in laptop display*».
- S15: «*Resolume can silently run on the weak integrated GPU*» / «мол-status runs silently on iGPU»; проверка — FPS в title bar + Task Manager: CPU≈100% ⇒ кодек, GPU≈100% ⇒ слои/эффекты, «*Neither maxed, still low FPS* ⇒ *Wrong GPU active (laptops)*».
- S14 (RU): «*При двух GPU сначала проверьте, на какой видеокарте работает игра*» и в Win11: «*Параметры → Система → Дисплей → Графика… выберите “Высокая производительность”*»; просадки после прогрева: «*Сопоставьте падение кадров с изменениями частот, температуры и мощности CPU и GPU*» / “Correlate frame drops with frequency/temperature/power changes.”
- S15 про тепло: «*GPUs throttle themselves above roughly 85-90°C*», «*Outdoor daytime shows are the classic killer — direct sun on a dark laptop cooks it fast*» / «троттлинг выше ~85–90 °C; дневные уличные шоу — классический убийца». RU-аналог S14: одна метрика ничего не диагностирует, нужен график времени кадра и 1% low: «*Запишите средний FPS и 1% low — показатель медленных кадров*».

### 2.3 Кодек контента решает: H.264 (CPU) против GPU-кодеков DXV/HAP/NV12

- S15: «*H.264 and H.265 are the number-one cause… Even a single H.264 clip can bottleneck your CPU*», «*Converting your content to DXV fixes roughly 90% of cases*» / «конвертация в DXV чинит ~90% случаев». Таблица: H.264 «stutters at 3 layers, unusable at 6», DXV3 «Smooth at 6 layers».
- S15 про разрешение: «*4K content on a 1080p output is pure waste… 1440p is ~1.8× and 4K is ~4×*» (относительно 1080p) и «*one 30Hz projector drags the whole rig down*» — Resolume упирается в самый медленный выход.
- NV12 как транспортный формат (не кодек): S22 в коде OBS: `vsi.format = VIDEO_FORMAT_NV12;` + `obs_output_set_video_conversion(...)`; очередь shared-memory пишет кадры с timestamp в `video_queue_write`. Практический смысл: vcam-путь уже полуплоскостной YUV420U; конверсии RGB↔NV12 — отдельная цена (подтверждено поиском pyvirtualcam: «Best Performance: Use NV12 input for zero-copy», но это search-only, в счёт открытых не входит).

### 2.4 Запись/стрим: выбор кодера пугает, дефолты разбросаны

- S13: «*Если вы играете и записываете этот же экран, выбирайте NVENC… Если игра не запущена… выбирайте x264. Эта одна строчка верна в 90% случаев*» и ключевая UX-жалоба: «*весь путь — переключить режим вывода на расширенный, найти и выбрать кодировщик, подобрать кодек и пресет — уже сам по себе барьер для тех, кто делает это впервые*» / “the whole path … is itself a barrier for first-timers.”
- S13 про качество: «*При одинаковом битрейте NVENC на RTX даёт картинку не хуже пресета x264 medium*» (Turing+), но «*x264 выигрывает, когда используется медленный пресет вроде slow*» — ценой CPU.
- S04 (RU): по NVENC «*На деле, разница в скорости кодирования почти отсутствует*» между p1 и p7, при этом «*Placebo оставляет значительно меньше цветовых артефактов*», чем Ultra Fast; `b_ref_mode each` даёт «*наилучшее качество*». Практический итог: пресет NVENC почти бесплатен по скорости — можно смело брать p5/p6 для записи.
- S03 (RU, независимый VMAF-тест, FFmpeg 7.1.1): NVENC `-preset p4 -tune ll -no-scenecut 1`; при 1080p потеря к libx264 всего −3.7% BD-BR (хуже на 3.7% битрейта), QSV −23.4%; важный флаг: «*`-vsync passthrough`… Алгоритм кодека может решать пропускать или добавлять кадры… Параметр заставляет кодек использовать ту же последовательность кадров*» (ныне `-fps_mode passthrough`). Для записи сета это критично: нельзя доверять кодеку дропать/дублировать кадры молча.
- S12: каноничные пресеты записи: NVENC `Constant QP 16-23, Preset P5, Keyframe 2, B-frames 2`; x264 `CRF 16-23, veryfast`; QSV `ICQ 16-23, TU4, B-Frames 3`.
- S10 (RU, стриминговые дефолты Яндекса): «*В поле **Битрейт** установите рекомендованное значение… Оптимальный битрейт… Full HD… 30 кадров… составляет 4000 Kbps*», «*Рекомендуем иметь в запасе примерно в 1,5 раза большую скорость исходящего соединения, чем ваш битрейт*», «*Интервал ключевых кадров… `1 s`*», «*Предустановка… `veryfast`… Увеличьте этот параметр, если ваше устройство недостаточно мощное*», профиль `baseline`. Замечание: Yandex-гайд по умолчанию ведёт в x264 — на слабом CPU это прямой путь к перегрузке (см. S13).
- S02 (RU, архивная команда): «*`-preset p7` Баланс скорости и качества. `p1` — быстрее, `p7` — качественнее*», «*`-cq 18` Качество: 0–51 (меньше = лучше). 18 — оптимально*», плюс `-temporal-aq 1 -spatial-aq 1 -movflags +faststart`.

### 2.5 Дрейф звука при записи (расхождение A/V) — три разных механизма

Механизм A — VFR-источник против фиксированной сетки (главный):
- S06 (RU): «*звук отстает от видео. в итоге в конце видоса кадры останавливаются, а аудиодорожка идет еще некоторое время*» / “audio lags; at the end frames stop while audio continues”. Причина найдена в треде: «*`-r` действует не на всё целиком, он действует на то, что в параметрах идёт после него*» — `-r` после `-i` отбрасывает кадры к 23.98 после чтения картинок как 25 fps.
- S20 (EN): «*FFmpeg audio out of sync after a transcode is almost always a variable-frame-rate source… meeting a fixed `-r`*»; детект: «*comparing `r_frame_rate` and `avg_frame_rate`… if they differ by more than about 1%, the source is VFR*»; фикс: «*`-fps_mode cfr -r 30 -af aresample=async=1000:first_pts=0`*», а «*`-itsoffset` for a fixed offset that never grows*» только для постоянного сдвига.
- S19 (EN): «*Never trust a sync check done only on the slate. Drift… is often invisible in the first ten seconds and obvious by minute twenty*» / «не верьте проверке только по хлопку в начале»; «*23.976 and 24 fps are genuinely different timebases*» накапливаются в секунды за час.

Механизм B — захват экрана в реальном времени (очереди/порядок входов):
- S05 (RU): «*Скорости для захвата хватает, но звук сильно отстаёт*»; советы треда: «*`-async 1` или `-af aresample=async=1`*», «*Увеличьте размер буфера… `-thread_queue_size 512`*»; эмпирика автора: «*В команде захвата сначала писать видео, а потом аудио, тогда если рассинхронизация и будет, то мелкая. Причём, большой `-thread_queue_size` для аудио сильно снижает фпс*» / “put video first, then audio; a big audio queue badly drops FPS”. И финальнаяuint-вмазка: «*в других случаях наблюдается чёткое отставание звука — где-то программно он тормозится или кладётся в контейнер не с тем таймингом*».

Механизм C — долгий сет/конкатенация:
- S20: склейка из 8 VFR-клипов по 20–60 мс ошибки даёт «*400 ms off*» в конце при `-c copy`; нормализовать каждый клип до склейки.
- S15 (видео-долгожитель): «*Performance that starts strong and decays over an hour is either thermal or memory*» + «*restart Resolume between sets — the most effective way to clear cached resources after hours*» / «перезапуск между сетами».

### 2.6 Виртуальная камера OBS/Windows 11: три отдельные поломки, которые путают

Поломка 1 — порядок и регистрация (самая частая):
- S09 (RU): «*Включается она отдельной кнопкой, а не вместе с запуском OBS… сначала запустите камеру в OBS, потом выбирайте её в программе*» / “start it in OBS first, then pick it in the app”; если кнопки нет: «*виртуальную камеру ставят скриптом `virtualcam-install.bat` от имени администратора*» из `…\data\obs-plugins\win-dshow`.
- S07 (RU): чек-лист по порядку: «*Запустите камеру, затем откройте приложение*» (приложения читают список камер при запуске); «*Проверьте конфиденциальность камеры в Windows… включите **Разрешить классическим приложениям доступ к камере***»; старая заглушка: «*Это заглушка OBS: приложение подключено к камере, но OBS ничего не отправляет*».
- S07 про разрешение: «*Виртуальная камера отправляет **выходной** размер OBS, а не размер холста*» и ловушка: «*Если поменять разрешение позже, приложение сохранит старый формат… пока вы не закроете и не откроете приложение заново*».

Поломка 2 — DirectShow против Media Foundation (архитектурная, не чинится настройкой):
- S07: «*В Windows это камера DirectShow, а не драйвер и не устройство Media Foundation*»; «*Приложение «Камера» Windows… её не показывает*»; цитата команды OBS (июнь 2026): «*преобразовать… в Media Foundation… “pretty low priority” (довольно низкий приоритет)*».
- S18: «*The OBS virtual camera is not a media foundation device, so it is not expected to work with applications that only support media foundation*» / «не является MF-устройством, работа с MF-only приложениями не ожидается». Предложенный в issue хак с `EnableFrameServerMode` закрыт как not planned/«likely an AI hallucination» — то есть это не фикс.

Поломка 3 — краши/конфликты и пустая поддержка:
- S08 (RU): «*При запуске виртуальной камеры в OBS studio вылетают любые приложения использующие её*» / “any app using it crashes on start”; ответ поддержки: «*Если камера виртуальная, то она создана каким-то приложением? Не совсем понятно, почему вопрос к системе*» — т.е. у пользователя нет рабочего пути диагностики на RU-стороне Microsoft.

Дополнительно (важно для VJ-сценария): S17: «*It's not possible to directly stream from Resolume. For that you'll need other software*» / «напрямую стримить из Resolume нельзя»; путь: NDI в OBS, а для Zoom/Meet — «*create a virtual cam… NDI Tools Virtual Input*» + «*Make sure your conference software is not running yet*» (порядок запуска критичен).

### 2.7 Прямые трансляции / микширование: задержка NDI против Spout/Syphon

- S15: «*sending video between apps on the same machine? Use Spout (Windows) or Syphon (Mac), not NDI — zero-copy GPU sharing*»; бюджет NDI: «*~150 Mbps per 1080p60 stream — wired gigabit, never WiFi*».
- S21 (EN show-репорт): «*frame rate unexpectedly drops during scene transitions while I'm transmitting… from TouchDesigner to Resolume using Spout*» при уже включённом high-performance NVIDIA; ответ: «*Nvidia “Threaded Optimization” can cause frame rate issues. In SpoutSettings, select “Off” rather than “Auto” and also select “High performance”*» + «*Check that both… are not registered with Windows graphics preference*».
- S17: Syphon на Mac «*with less latency than NDI*» — тот же принцип: локально zero-copy лучше сети.

### 2.8 Аварийный порядок на шоу (практический плейбук)

- S15, «If You're Mid-Show Right Now»: «*Bypass unused layers — the eye icon, not the opacity slider. Layers at 0% opacity still eat GPU*»; «*Remove heavy effects — blur and distortion… Every effect is another render pass*»; «*Switch to lower-resolution backup content*»; «*Close background apps*»; «*Between sets, restart Resolume*».
- S15 про Windows: «*Power plan → High Performance*», «*Kill the game stack: GeForce Experience overlay/Shadowplay off… Xbox Game Bar and Game Mode off*», «*Drivers from nvidia.com/amd.com, never Windows Update*», «*DMA Textures → Force ON*»; про USB: «*USB selective suspend Disabled (that one saves your MIDI controller mid-set)*» — прямое попадание в MIDI-боль VJ.

## 3. Боли, ранжированные по частоте (сколько открытых источников бьют в точку)

| Ранг | Боль | Источники | Суть одной фразой |
|---|---|---|---|
| 1 | Перегрузка GPU/кодировщика, «encoding overloaded» | S01, S11, S13, S14, S15, S16, S21 (7) | GPU занят рендером/сценами; невидимые источники и эффекты тоже стоят |
| 2 | Не тот GPU (Optimus/iGPU) + Win11 Graphics вместо внутриигрового профиля | S14, S15, S16, S21 (4) | Молча работает на слабом GPU; лечится только проверкой активного адаптера |
| 3 | Неправильный кодек контента/записи (H.264 CPU-декод; x264 против NVENC/QSV) | S02, S03, S04, S12, S13, S15 (6) | Выбор кодера — барьер; NVENC p5/p6 + CQP16–23 — рабочий дефолт записи |
| 4 | Троттлинг/перегрев и деградация за час сета | S14, S15 (2 сильных + S11 косвенно) | Падает FPS после прогрева; рестарт между сетами как костыль |
| 5 | Дрейф A/V: VFR против CFR, позиция `-r`, очереди захвата | S05, S06, S19, S20 (4) | Растущий сдвиг ≠ постоянный offset; `-itsoffset` лечит только константу |
| 6 | Вирткамера не видна/не стартует (порядок, права, установка) | S07, S08, S09, S17 (4) | Сначала Start, потом приложение; `virtualcam-install.bat` от админа |
| 7 | Вирткамера невидима в MF-only приложениях (Win Камера, новые Teams-пути) | S07, S18 (2, но архитектурно) | DirectShow-камера не появится в MF-only; хак с реестром не работает |
| 8 | Несоответствие разрешения/FPS: 4K на 1080p, самый медленный выход, смена формата vcam на лету | S07, S15 (2) | Платишь за декод лишних пикселей; смена разрешения требует перезапуска приёмника |
| 9 | NDI по сети вместо локального zero-copy; Threaded Optimization/Win graphics preference | S15, S17, S21 (3) | Spout/Syphon локально; NVIDIA-настройки ломают переходы сцен |

Примечание к частоте: ранги 2 и 3 близки; в RU-выборке сильнее S01/S13/S14, в EN — S15/S16. VDMX отдельной RU-практики не нашлось (см. §5) — ранг строить не на чем.

## 4. Выводы для OpenVJ (UX/перф/рендер)

1. **Активный GPU — на первый экран, не в FAQ.** Постоянный бейдж «рендер: <GPU> / захват: <GPU> / кодировщик: <NVENC/QSV/x264>» + предупреждение, если рендер на iGPU при наличии дискретной (S14: «*сначала проверьте, на какой видеокарте работает*»; S15: «*silently run on the weak integrated GPU*»). Плюс кнопка-помощник «показать в Параметрах Windows 11 → Графика» — дешевле, чем учебник по Optimus.
2. **Пресет записи одним кликом вместо дерева настроек.** Барьер S13 («*уже сам по себе барьер*») снимается пресетом «Запись сета (NVENC/QSV): CQP 18–20, preset p5/p6, keyframe 2с, B-frames 2, `-fps_mode passthrough`» по образцу S12/S03/S04 и стримовым пресетом «CBR, битрейт ≤ uplink/1.5, keyframe 1s» по S10. Параметр passthrough обязателен: молчаливый дроп/дубль кадров кодека ломает и метрики, и тайминги (S03).
3. **Байпас, а не прозрачность.** Слои/эффекты с opacity 0% в Resolume продолжают декодироваться (S15); для OpenVJ — честный `Sleep`/исключение ноды из графа при нулевом вкладе и видимый индикатор стоимости ноды. Аварийная кнопка шоу-режима: «выключить всё неиспользуемое» (S15).
4. **CFR-дисциплина на входе и в записи.** Проверка при импорте/захвате: `r_frame_rate` vs `avg_frame_rate` (S19/S20), предупреждение VFR, нормализация в CFR до микширования; в записи сета — фиксированная сетка + `aresample`-стиль подгонка аудио, а не `-itsoffset` наугад (S20). Диагностика дрейфа — замер сдвига в начале/середине/конце, а не «по хлопку» (S19).
5. **Вирткамера: делать MF-вариант сразу, а порядок запуска — в UI.** Урок S07/S18: DirectShow-камера невидима в MF-only приложениях, а «починить» реестром нельзя. Для OpenVJ на Win11 нужен `MFCreateVirtualCamera`-путь (NV12, S22) до того, как пользователь встретит стену S18; плюс встроенная подсказка порядка «сначала камера, потом приложение» и диагностика «заглушка/нет кнопки/нет прав» по образцу S07/S09, а не пустой поддержки как в S08.
6. **Watchdog долгого сета.** График frame-time + температура/частоты (S14) и мягкое предупреждение «деградация после прогрева» вместо молчаливого троттлинга (S15: 85–90 °C). Рестарт между сетами — костыль Resolume; в OpenVJ нужен реальный сброс кэшей/VRAM без рестарта.
7. **Локально — Spout/zero-copy, не NDI.** Для связок внутри одной машины не тянуть NDI (S15/S17); настройки NVIDIA/Windows graphics preference показывать как часть диагностики дропов на переходах (S21).
8. **Слабый ПК — честный режим, а не «всё включено».** S01 показывает спрос на лёгкий путь (720p30, минимум оверлеев). Для OpenVJ это пресеты «1080p60 / 720p30 / half-res автодеградация» с явным бюджетом кадра, а не молчаливые просадки.

## 5. Пробелы (чего не нашлось / не открыто)

- **VDMX по-русски/по-украински: практического корпуса не нашлось.** Русские запросы про VDMX возвращали нерелевантный мусор (игры, VMWare), украинский запрос про VJ/стрим — в основном японские/EN страницы Resolume. Вывод осторожный: в RU/UA публичном поле VDMX как тема почти отсутствует; сравнивать OpenVJ-vs-VDMX по RU-практике не на чем. Нужен отдельный EN-источник по VDMX, если это важно.
- **Украинский пласт тонкий.** Прямой UA-запрос («влаштування OBS віртуальна камера…») не дал UA-статей уровня S07/S09; HowTo MediaDoma имеет UA-версию сайта, но открытая страница — RU. UA-практики VJ-сета в выдаче не видно — это пробел выборки, а не доказательство отсутствия явления.
- **NV12 из первых рук мало.** Открыт только код OBS (S22: формат NV12 в vcam-очереди). Утверждения про «NV12 = zero-copy» из поиска (pyvirtualcam и др.) в счёт открытых не вошли; для инженерного решения по захвату нужен отдельный проход по MF/DShow источникам.
- **4 неудавшихся fetch** (см. шапку): VIAVISION RU про дропы Resolume, docs-python.ru про ffmpeg-фильтры, streamvi про перегрузку, Reddit/ Medium про show-инциденты. Их сниппеты подсказывают те же выводы, что и открытые S15/S21, но как цитаты не используются — при необходимости добить отдельным lane.
- **YouTube-транскрипты не открывались** (в выдаче были заголовки/описания, но тела не фетчились) — видео-гайды по OBS/Resolume в счёт не вошли.
- **vc.ru / dtf / club.dns / ixbt-профильные VJ-форумы** прямого материала по заданным темам не дали (ixbt всплывал только по захвату с VHS и VMWare); Habr + тематические гайды (S07/S09/S13/S14) закрыли RU-сторону сильнее, чем форумы.

---

*Кратко одной строкой для родителя: главные враги практика — не «слабый ПК» сам по себе, а молча неверный GPU/кодек, VFR-дрейф и DirectShow-стена Win11; OpenVJ выигрывает, если показывает активный GPU, даёт пресет записи в один клик, держит CFR и сразу идёт в MF+NV12.*
