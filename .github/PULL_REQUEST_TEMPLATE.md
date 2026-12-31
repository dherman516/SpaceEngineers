# Pull Request Template for SE2 Save Editor

## Checklist Before Creating PR

- [ ] All tasks documented as issues in `.github/TICKET-*.md` files
- [ ] Issue status shows progress: 📝 READY → 🚧 IN PROGRESS → ✅ COMPLETE
- [ ] **PR description includes:**
  - `Fixes #ISSUE_NUMBER` (or `Closes #ISSUE_NUMBER`) to auto-close on merge
- [ ] All acceptance criteria met as defined in corresponding issue file
- [ ] Code reviewed and tested
- [ ] Performance benchmarks pass (if applicable)

## PR Description Template

```markdown
# PR: [Short description]

**Issue**: #XXX - Link to `.github/TICKET-XXX-TITLE.md`

## Summary
[Brief summary of changes]

## Changes
- [List of file changes]
- [Key implementation details]

## Testing
- [ ] Unit tests pass
- [ ] Manual testing completed
- [ ] Performance benchmarks met (if applicable)

## Related Issue
Fixes #XXX - See `.github/TICKET-XXX-TITLE.md` for full issue tracking

---

**Note**: Do not merge until:
1. All checklist items in the corresponding issue file are complete
2. PR description references `Fixes #ISSUE_NUMBER`
3. Code review approved
```

## How to Close Issues via Pull Requests

### Automatic Closing (Recommended)
Add to your PR description:
```markdown
Fixes #51
```
or
```markdown
Closes #42
```

GitHub will automatically close the issue when the PR is merged.

### Manual Commit Messages
If you prefer to close via commit message:
```bash
git commit -m "Add Vortice renderer support - Closes #51"
```

### Verification Steps

Before merging:
1. ✅ Issue file (`.github/TICKET-*.md`) shows ✅ COMPLETE status
2. ✅ All checklist items in issue are checked off
3. ✅ PR description contains `Fixes #N` or `Closes #N`
4. ✅ Acceptance criteria met (see issue file)
5. ✅ Code passes all tests

## Issue File Checklist

When your PR is ready to close an issue:

- [ ] Open `.github/TICKET-NUMBER-TITLE.md`
- [ ] Verify all `[ ]` checklists are changed to `[x]`
- [ ] Change status from `🚧 IN PROGRESS` to `✅ COMPLETE`
- [ ] Update any performance metrics in "Acceptance Criteria" table
- [ ] Link PR number when completed: "PR #XXX merged - Issue closed"

## Notes

- Use `Fixes #N` for automatic closing on merge
- Use `Closes #N` for alternative syntax (same effect)
- Commit messages can also reference issues: `Closes #51`
- Multiple issues can be referenced: `Fixes #42, #51`