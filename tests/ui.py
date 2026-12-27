from playwright.sync_api import expect, sync_playwright

with sync_playwright() as p:
    browser = p.chromium.launch()
    for width in (390, 1440):
        page = browser.new_page(viewport={"width": width, "height": 900})
        page.goto("http://127.0.0.1:5080/")
        page.get_by_label("Username").fill("customer")
        page.get_by_label("Password").fill("customer-demo")
        page.get_by_role("button", name="Sign in").click()
        expect(page.get_by_role("button", name="Sign out")).to_be_visible()
        page.get_by_role("button", name="Choose Graphite set").press("Enter")
        expect(page.get_by_label("Quantity")).to_be_focused()
        page.get_by_role("button", name="Place test order").click()
        expect(page.locator("#status")).to_have_text("Mock order paid.", timeout=45000)
        expect(page.locator("#notice")).to_contain_text("Notification received", timeout=10000)
        assert page.evaluate("document.documentElement.scrollWidth === innerWidth")
        page.close()
    print("PASS keyboard checkout, paid notification and no overflow at 390 and 1440 CSS pixels")
