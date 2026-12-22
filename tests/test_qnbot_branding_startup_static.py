from pathlib import Path
import base64
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
BOT = ROOT / "src" / "Bot"


def test_qnbot_icon_source_is_valid_windows_ico_and_project_application_icon():
    encoded = "".join((BOT / "Asset" / "image" / "qnbot.ico.base64").read_text(encoding="ascii").split())
    icon = base64.b64decode(encoded, validate=True)
    assert icon[:4] == b"\x00\x00\x01\x00"
    assert int.from_bytes(icon[4:6], "little") >= 1
    project = ET.parse(BOT / "Bot.csproj").getroot()
    ns = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}
    assert project.find(".//m:ApplicationIcon", ns).text == r"Asset\image\qnbot.ico"
    assert any(x.attrib.get("Include") == r"Asset\image\qnbot.ico" for x in project.findall(".//m:Resource", ns))


def test_startup_splash_is_compiled_and_shown_around_real_initialization():
    project = ET.parse(BOT / "Bot.csproj").getroot()
    ns = {"m": "http://schemas.microsoft.com/developer/msbuild/2003"}
    assert project.find(".//m:Page[@Include='AssistWindow\\SplashWindow.xaml']", ns) is not None
    assert project.find(".//m:Compile[@Include='AssistWindow\\SplashWindow.xaml.cs']", ns) is not None
    xaml = ET.parse(BOT / "AssistWindow" / "SplashWindow.xaml").getroot()
    assert xaml.attrib.get("Width") == "470"
    assert "ProgressBar" in (BOT / "AssistWindow" / "SplashWindow.xaml").read_text(encoding="utf-8-sig")
    tray = (BOT / "AssistWindow" / "NotifyIcon" / "WndNotifyIcon.xaml.cs").read_text(encoding="utf-8-sig")
    assert "splash.Show()" in tray
    assert "await BootStrap.Init()" in tray
    assert "splash.Close()" in tray
    assert tray.index("splash.Show()") < tray.index("await BootStrap.Init()") < tray.index("splash.Close()")


def test_startup_splash_animation_targets_card_not_window():
    xaml_path = BOT / "AssistWindow" / "SplashWindow.xaml"
    xaml_text = xaml_path.read_text(encoding="utf-8-sig")
    root = ET.parse(xaml_path).getroot()
    ns = {
        "w": "http://schemas.microsoft.com/winfx/2006/xaml/presentation",
        "x": "http://schemas.microsoft.com/winfx/2006/xaml",
    }
    window = root
    assert window.tag == "{http://schemas.microsoft.com/winfx/2006/xaml/presentation}Window"
    assert window.find("w:RenderTransform", ns) is None
    card = root.find(".//w:Border[@x:Name='SplashCard']", ns)
    assert card is not None
    assert card.find("w:Border.RenderTransform/w:TranslateTransform", ns) is not None
    assert 'Storyboard.TargetName="SplashCard"' in xaml_text
    assert 'Storyboard.TargetProperty="(UIElement.RenderTransform).(TranslateTransform.Y)"' in xaml_text
