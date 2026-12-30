## Summary

<!-- Describe what this PR changes and why. -->

## Type of Change
- [ ] Bug fix
- [ ] New feature
- [ ] Previewer / file format support
- [ ] Performance / power optimization
- [ ] UI / UX improvement
- [ ] Documentation / CI

## Verification Checklist
- [ ] `dotnet build WinLook.slnx -c Release -p:Platform=x64` succeeds with 0 errors
- [ ] Tested Spacebar open, Arrow-key scrubbing, and `Space` / `Esc` close in Windows 11 File Explorer (including tabs) and Desktop
- [ ] Verified Keep Awake modes and tray menu behavior
- [ ] Checked both Dark and Light Windows 11 themes and DPI scaling (if touching UI)
- [ ] Verified no polling timers or unbounded memory allocations were introduced
