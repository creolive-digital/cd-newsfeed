const { defineConfig, devices } = require('@playwright/test');
module.exports = defineConfig({
  testDir: './tests/browser',
  fullyParallel: true,
  timeout: 30000,
  use: { baseURL: 'http://127.0.0.1:5164', serviceWorkers: 'block', screenshot: 'only-on-failure', trace: 'retain-on-failure', ...(process.env.PLAYWRIGHT_CHANNEL ? { channel: process.env.PLAYWRIGHT_CHANNEL } : {}) },
  projects: [
    { name: 'desktop', use: { ...devices['Desktop Chrome'] } },
    { name: 'mobile', use: { ...devices['Pixel 7'] } }
  ],
  webServer: {
    command: 'dotnet run --no-launch-profile --urls http://127.0.0.1:5164',
    url: 'http://127.0.0.1:5164/api/news/categories',
    reuseExistingServer: false,
    timeout: 120000,
    env: { USE_INMEMORY_DB: 'true', INMEMORY_DB_NAME: 'TelegramBrowserChecks', ASPNETCORE_ENVIRONMENT: 'Testing', Telegram__Enabled: 'false', Gemini__ApiKeys__0: '', GEMINI_API_KEY: '' }
  }
});
