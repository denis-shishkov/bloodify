# Shalala · веб-плеер

Ветка shalala содержит веб-адаптацию интерфейса Bloodify для музыкального портала. Исходный клиент macOS остаётся в корне. Для веб-версии используются React, Next.js App Router, lucide-react и браузерный Web Audio API.

Это модуль портала. Для запуска нужны хост Shalala и его сервисы каталога и профиля. Каталог shalala/app/player соответствует portal/web/app/player, а shalala/tests содержит сценарии Playwright. В каталоге portal/web запустите npm run dev и откройте http://127.0.0.1:3091/player. Проверки выполняются командами npm run check и npx playwright test bloodify.spec.ts.

## Интеграция

- Корневой Playback сохраняет один HTMLAudioElement при навигации. Хук usePlayback предоставляет saved, listen, playRadio, hasCatalogFile, activeCatalog и deck. В deck находятся audio (ref), files, idx, change, move, remove, open, repeat, setRepeat, error, shuffle и close.
- Модуль music/data предоставляет read и типы каталога. GET /player/catalog принимает q для поиска либо kind (artists или albums) и id для просмотра. Доступность проверяется через /api/v1/audio/availability перед созданием очереди. Решение о выдаче записи всегда принимает сервер потока.
- Модули music/account и music/catalog-artwork предоставляют профиль, рекомендации, избранное и обложки. Портал и его серверная конфигурация поставляются отдельно.
- Локальные файлы воспроизводятся через object URL в текущей вкладке. При очистке очереди ссылки освобождаются. Ctrl+K переводит фокус в поиск, пробел управляет паузой, Esc закрывает визуализацию.
