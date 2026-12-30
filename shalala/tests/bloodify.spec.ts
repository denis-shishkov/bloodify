import { test, expect } from "@playwright/test";
function silence(name: string) {
  const buffer = Buffer.alloc(44 + 8000 * 30, 128);
  buffer.write("RIFF", 0);
  buffer.writeUInt32LE(buffer.length - 8, 4);
  buffer.write("WAVEfmt ", 8);
  buffer.writeUInt32LE(16, 16);
  buffer.writeUInt16LE(1, 20);
  buffer.writeUInt16LE(1, 22);
  buffer.writeUInt32LE(8000, 24);
  buffer.writeUInt32LE(8000, 28);
  buffer.writeUInt16LE(1, 32);
  buffer.writeUInt16LE(8, 34);
  buffer.write("data", 36);
  buffer.writeUInt32LE(buffer.length - 44, 40);
  return { name, mimeType: "audio/wav", buffer };
}
test("local files share playback with the catalog without uploading", async ({
  page,
}) => {
  const uploads: string[] = [];
  page.on("request", (r) => {
    if (r.url().includes("listener/upload")) uploads.push(r.url());
  });
  await page.goto("/player");

  await page
    .locator(".bp input[type=file]")
    .setInputFiles([silence("one.wav"), silence("two.wav")]);
  const button = (name: string) =>
    page.getByRole("button", { name, exact: true });
  await expect(button("Пауза")).toBeVisible();
  await button("Следующий").click();
  await expect(page.locator(".bp-now")).toContainText("two.wav");
  await button("Выше").last().click();
  await expect(page.locator(".bp-row").first()).toContainText("two.wav");
  await button("Повтор трека").click();
  await expect(page.locator("audio")).toHaveJSProperty("loop", true);
  await button("Визуализация").click();
  await expect(page.locator(".bp-spectrum canvas")).toBeVisible();
  await page.keyboard.press("Escape");
  await button("Пауза").click();
  await button("Играть").click();
  await page.locator(".bp-logo").click();
  await expect(page.locator(".local-player")).toBeVisible();
  await expect(page.locator("audio")).toHaveJSProperty("paused", false);
  await page.getByLabel("Открыть плеер").click();
  await expect(page.locator(".bp-now")).toContainText("two.wav");
  await page.getByLabel("Очередь", { exact: true }).click();
  await button("Очистить очередь").click();
  await expect(page.locator("audio")).toHaveCount(0);
  expect(uploads).toEqual([]);
});
test("mobile search and availability", async ({ page }) => {
  await page.setViewportSize({ width: 375, height: 720 });
  await page.route("**/player/catalog?*", (r) =>
    r.fulfill({ json: { tracks: [{ id: 12, name: "Sample" }] } }),
  );
  await page.route("**/audio/availability?*", (r) =>
    r.fulfill({ json: { ids: [] } }),
  );
  await page.goto("/player");
  await page.getByPlaceholder("Поиск музыки").fill("Sample");
  await expect(page.locator(".bp-row button").first()).toBeDisabled();
  await expect(page.locator(".bp-row a")).toHaveAttribute(
    "href",
    "/music/tracks/12",
  );
  expect(
    await page
      .locator(".bp-body")
      .evaluate((el) => el.scrollWidth <= el.clientWidth),
  ).toBe(true);
});

test("personal mix plays only available catalog audio", async ({ page }) => {
  await page.route("**/listener/picks", (r) =>
    r.fulfill({
      json: {
        user: {
          favorites: [],
          picks: {
            mix: [
              {
                item: {
                  id: 42,
                  name: "Test track",
                  artists: [{ id: 7, name: "Sample" }],
                },
              },
              { item: { id: 43, name: "Unavailable" } },
            ],
          },
        },
      },
    }),
  );
  await page.route("**/audio/availability?*", (r) =>
    r.fulfill({ json: { ids: [42] } }),
  );
  await page.route("**/audio/42", (r) =>
    r.fulfill({ body: silence("test.wav").buffer, contentType: "audio/wav" }),
  );
  await page.goto("/player");
  await page.locator(".bp-links").getByText("Для вас").click();
  await page.locator(".bp-all").click();
  await expect(page.locator("audio")).toHaveAttribute(
    "src",
    "/api/v1/audio/42",
  );
  await expect(page.locator(".bp-play")).toHaveAttribute("aria-label", "Пауза");
  await expect(page.getByLabel("Следующий", { exact: true })).toBeDisabled();
  await expect(page.locator(".bp-now")).toContainText("Test track");
});
