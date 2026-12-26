# Windows port: design

**Why:** use Glide on a Windows 11 PC; the original only runs on macOS.
**Goals:** the same features and safety checks, natively. **Not goals:** changing the macOS app; Windows on Arm; signing.

**Approaches considered**
1. *C#/WPF port in this fork* (chosen): native UI Automation, input and windows; the core logic is carried over with its tests.
2. *Compile the Swift core on Windows*: keeps one core, but Swift has no practical Windows UI story.
3. *Use an existing port or walidboulanouar/freefall*: quickest, but a different app without Glide's Claude sign-in and drawings.

**Decisions:** code in `windows/`; roles keep the macOS "AX" names so the checks stay comparable; `cmd` in a model's reply means Ctrl; extra checks for PowerShell and cmd, the Recycle Bin, Alt+F4 and Outlook; voice uses whisper.cpp locally; GitHub Actions builds and tests on Windows.
