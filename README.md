echo — audiogram stepper rows: fix overlapping + / − buttons

On your phone the left ear's [+] and the right ear's [−] were sitting on
top of each other, and one button was pushed past the card's right edge. This
also updates the label test to follow your "1k / 2k" change (which had broken
one test), and centres the − / + glyphs inside their buttons (they were stuck
to the top-left corner on the device too).
Root cause

Each row is a Grid with ColumnDefinitions="76,*,*". On a ~360 dp phone the
two star columns only get ~110 px each, but every ear stepper was a fixed
34 + 4 + 44 + 4 + 34 = 120 px horizontal StackPanel. Fixed-size content
inside a narrower star column overflows to the right — so the left ear's [+]
spilled into the right ear's [−] and the last button ran past the card edge.
There was no margin/padding to tune because the overlap comes from the grid
sizing, not from spacing around the buttons.
Fix (src/Echo/Views/AudiogramPage.axaml)
Before

After
ColumnDefinitions="76,*,*"	ColumnDefinitions="48,*,*" + ColumnSpacing="12" — labels are at most 3 chars ("250", "8k"), so the label column can give the two ears much more room.
Stepper = horizontal StackPanel with a fixed 44 px value	Stepper = Grid ColumnDefinitions="34,*,34" — the − / + buttons are pinned to the edges of their own column and the dB value floats in the flexible middle. A star column can never push buttons into the neighbouring column, so overlap becomes impossible at any width (320 dp worst case still fits: value column 24 px, buttons untouched).
MaxWidth=160 on the stepper grid	Kept — on desktop the steppers stay compact (capped at 160 px) and centered instead of stretching across the whole card.
Buttons with inline Width/Height/Padding	Classes="stepper" + a page-local <UserControl.Styles> block that also sets HorizontalContentAlignment/VerticalContentAlignment to Center — the − / + glyphs now sit in the middle of their buttons (they were top-left before, on the device too).
Your "1k / 2k" change

Your commit 0e82e97 changed Audiogram.Label to show 1k / 2k — the chart
x-axis and the table both pick it up automatically (they share Label()).
tests/Echo.Core.Tests/AudiometryTests.cs still asserted "1000", so the
suite was red (1 failed / 42 passed). The test now asserts
250 / 500 / 1k / 2k / 4k / 8k and a stale comment in Audiogram.cs was
updated to match. Your Label() logic itself is untouched.
Changes (3 files)
File

Change
src/Echo/Views/AudiogramPage.axaml	Responsive row layout + page-local stepper style (see above).
tests/Echo.Core.Tests/AudiometryTests.cs	Label test follows the 1k/2k change; now covers 250/500/1k/2k/4k/8k.
src/Echo.Core/Audiometry/Audiogram.cs	Comment only: ("250", "1000", "4k") → ("250", "1k", "4k").
Verify
git apply echo-fix-steppers.patch       # base = 0e82e97 (your latest push)
dotnet test tests/Echo.Core.Tests/Echo.Core.Tests.csproj

43/43 tests pass. Echo desktop build: 0 warnings. Headless renders of the page
at 320 / 360 / 412 dp and desktop width are in download/ui-preview-steppers/
— no overlap anywhere, and 360 dp matches your phone's layout.
Apply manually instead?

Copy the files from this folder over the repo at the same relative paths.
