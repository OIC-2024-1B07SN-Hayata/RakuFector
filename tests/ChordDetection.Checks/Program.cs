using ChordDetection.Core;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Notes;
using ChordDetection.Core.Music;
using ChordDetection.Core.Models;
using ChordDetection.Core.Segmentation;
using Su = ChordDetection.Evaluation.Suite;

int passed = 0;
void Check(bool condition, string label) { if (!condition) throw new Exception("FAIL " + label); passed++; Console.WriteLine("PASS " + label); }

var catalog = ChordCatalog.Default;
ChordResult Chord(int root, string symbol = "") => new(root, catalog[symbol], null, 1);
DisplayedChord At(double start, double end, ChordResult chord) => new(start, end, chord);

var C = Chord(0); var Am = Chord(9, "m"); var F = Chord(5); var G = Chord(7);
var noChord = new ChordResult(0, null, null, 0);

// ---------- BarGrid ----------
var grid = new BarGrid(120, 4); // 2 s per bar
Check(Math.Abs(grid.BarSeconds - 2) < 1e-9, "120 BPM 4/4 bar is 2 s");
Check(grid.BarStart(3) == 6, "bar 4 starts at 6 s");
Check(grid.BarIndexAt(5.99) == 2 && grid.BarIndexAt(6) == 3, "bar index at boundary");
Check(grid.BarCount(7) == 4 && grid.BarCount(8) == 4 && grid.BarCount(0) == 0, "bar count covers the audio");
var shifted = new BarGrid(90, 3, 0.08);
Check(Math.Abs(shifted.BarSeconds - 2) < 1e-9 && Math.Abs(shifted.BarStart(1) - 2.08) < 1e-9, "offset and 3/4");
Check(Throws(() => new BarGrid(0, 4)) && Throws(() => new BarGrid(120, 0)), "invalid tempo rejected");
Check(grid.NearestBarStart(2.9) == 2 && grid.NearestBarStart(3.1) == 4 && grid.NearestBarStart(0.4) == 0, "nearest bar line");
Check(Math.Abs(shifted.NearestBarStart(1.5) - 2.08) < 1e-9 && Math.Abs(shifted.NearestBarStart(0.5) - 0.08) < 1e-9, "nearest bar line with offset");
Check(Math.Abs(new BarGrid(120, 4, 0.5).NearestBarStart(-0.6) - (-1.5)) < 1e-9, "nearest bar line before bar 1");
Check(grid.NearestLine(1.2, 4) == 1.0 && grid.NearestLine(1.3, 4) == 1.5, "nearest beat");
Check(grid.NearestLine(0.13, 16) == 0.125 && grid.NearestLine(0.06, 16) == 0, "nearest 16th note");
Check(Math.Abs(new BarGrid(120, 4, 0.1).NearestLine(1.2, 4) - 1.1) < 1e-9, "nearest beat with offset");
Check(Throws(() => grid.NearestLine(1, 0)), "no lines rejected");

// ---------- DegreeNamer ----------
string Degrees(MusicKey key, MinorDegreeBase minorBase, params ChordResult[] chords) =>
    string.Join(" ", chords.Select(c => DegreeNamer.Degree(c, key, minorBase)));
var keyC = new MusicKey(0, false);
var keyAm = new MusicKey(9, true);
const MinorDegreeBase relative = MinorDegreeBase.RelativeMajor, tonic = MinorDegreeBase.MinorTonic;
var E7 = Chord(4, "7");

Check(Degrees(keyC, relative, C, Chord(2, "m7"), Chord(7, "7"), Am, Chord(11, "m7b5")) == "Ⅰ Ⅱm7 Ⅴ7 Ⅵm Ⅶm7b5",
    "diatonic degrees in C");
Check(Degrees(keyC, relative, Chord(10), Chord(6), Chord(3, "M7"), Chord(8)) == "♭Ⅶ ♯Ⅳ ♭ⅢM7 ♭Ⅵ", "borrowed chords in C");
Check(DegreeNamer.Degree(new ChordResult(0, catalog[""], 4, 1), keyC) == "Ⅰ/Ⅲ", "slash bass as degree");
Check(DegreeNamer.Degree(new ChordResult(2, catalog[""], 6, 1), keyC) == "Ⅱ/♯Ⅳ", "slash bass outside the scale");
Check(Degrees(keyAm, relative, Am, F, G, C, E7) == "Ⅵm Ⅳ Ⅴ Ⅰ Ⅲ7", "minor key: relative major is Ⅰ (default)");
Check(Degrees(keyAm, tonic, Am, F, G, C, E7) == "Ⅰm ♭Ⅵ ♭Ⅶ ♭Ⅲ Ⅴ7", "minor key: minor tonic is Ⅰ");
Check(Degrees(keyC, tonic, C, G) == "Ⅰ Ⅴ", "minor base does not change a major key");
Check(Degrees(new MusicKey(2, false), relative, Chord(2), Chord(11, "m"), Chord(7), Chord(9)) == "Ⅰ Ⅵm Ⅳ Ⅴ",
    "transposed progression keeps its degrees");
Check(DegreeNamer.Degree(noChord, keyC) == ChordResult.NoChordName, "N.C. stays N.C.");

// ---------- Scale / Fretboard ----------
bool SameSet(IReadOnlySet<int> set, params int[] expected) => set.SetEquals(expected);
Check(SameSet(Scale.PitchClassesOf(keyC, ScaleType.Major), 0, 2, 4, 5, 7, 9, 11), "C major scale");
Check(SameSet(Scale.PitchClassesOf(keyAm, ScaleType.NaturalMinor), 0, 2, 4, 5, 7, 9, 11)
    && Scale.RootFor(keyAm, ScaleType.NaturalMinor) == 9, "A natural minor: same notes, root A");
Check(Scale.RootFor(keyC, ScaleType.MinorPentatonic) == 9
    && SameSet(Scale.PitchClassesOf(keyC, ScaleType.MinorPentatonic), 9, 0, 2, 4, 7), "key C, minor pentatonic → A minor pentatonic");
Check(Scale.RootFor(keyAm, ScaleType.MajorPentatonic) == 0, "key Am, major pentatonic → C major pentatonic");
Check(Scale.PitchClassesOf(keyAm, ScaleType.Blues).Contains(3) && Scale.PitchClassesOf(keyAm, ScaleType.Blues).Count == 6, "blues has the ♭5");
Check(Scale.DefaultFor(keyC) == ScaleType.Major && Scale.DefaultFor(keyAm) == ScaleType.NaturalMinor, "default scale follows the key");
Check(Scale.IntervalName(3) == "♭3" && Scale.IntervalName(7) == "5" && Scale.IntervalName(12) == "R", "interval names");

Check(Fretboard.PitchClassAt(5, 0) == 4 && Fretboard.PitchClassAt(5, 5) == 9 && Fretboard.PitchClassAt(0, 12) == 4, "fretboard pitch classes");

var amScale = Scale.PitchClassesOf(keyAm, ScaleType.NaturalMinor);
var plain = Fretboard.Marks(amScale, 9, null);
Check(plain.All(m => m.Kind is FretMarkKind.ScaleNote or FretMarkKind.ScaleRoot), "no chord → scale dots only");
Check(plain.Single(m => m.StringIndex == 5 && m.Fret == 5).Kind == FretMarkKind.ScaleRoot, "6th string 5th fret is the root A");
Check(plain.Any(m => m.StringIndex == 5 && m.Fret == 1), "F on 6th string 1st fret is in Am");
Check(!plain.Any(m => m.StringIndex == 5 && m.Fret == 2), "F# is not in Am");
Check(Fretboard.Marks(amScale, 9, noChord).SequenceEqual(plain), "N.C. → no chord dots");
Check(Fretboard.Marks(amScale, 9, null, capo: 3).All(m => m.Fret >= 3), "no dots below the capo");

var withE7 = Fretboard.Marks(amScale, 9, E7);
Check(withE7.Where(m => m.PitchClass == 8).All(m => m.Kind == FretMarkKind.ChordToneOutsideScale)
    && withE7.Any(m => m.PitchClass == 8), "G# of E7 is outside Am");
Check(withE7.Where(m => m.PitchClass == 4).All(m => m.Kind == FretMarkKind.ChordRoot), "E is the chord root");
Check(withE7.Where(m => m.PitchClass == 2).All(m => m.Kind == FretMarkKind.ChordTone), "D (♭7 of E7) is a chord tone in the scale");
Check(withE7.Where(m => m.PitchClass == 9).All(m => m.Kind == FretMarkKind.ScaleRoot), "A stays the scale root");

// ---------- Chord forms ----------
// Every root × every chord type has a form, and every form is playable and sounds the chord.
var formProblems = new List<string>();
foreach (var type in catalog.Types)
{
    for (int root = 0; root < 12; root++)
    {
        var chord = new ChordResult(root, type, null, 1);
        var forms = ChordForms.For(chord);
        if (forms.Count == 0) { formProblems.Add($"{chord.Name}: no form"); continue; }
        var tones = Fretboard.ChordTones(chord);
        foreach (var form in forms)
        {
            var played = Enumerable.Range(0, 6).Where(s => form.FretOn(s) is not null)
                .Select(s => Fretboard.StandardTuning[s] + form.FretOn(s)!.Value).ToList();
            var fretted = form.Frets.Where(f => f > 0).Select(f => f!.Value).ToList();
            if (!played.All(p => tones.Contains(PitchClasses.Of(p)))) formProblems.Add($"{chord.Name} {form}: note outside the chord");
            if (!played.Any(p => PitchClasses.Of(p) == root)) formProblems.Add($"{chord.Name} {form}: no root");
            if (PitchClasses.Of(played.Min()) != root) formProblems.Add($"{chord.Name} {form}: bass is not the root");
            if (fretted.Count > 0 && fretted.Max() - fretted.Min() > 3) formProblems.Add($"{chord.Name} {form}: too wide");
            if (form.MaxFret > Fretboard.DefaultFretCount) formProblems.Add($"{chord.Name} {form}: above fret 15");
        }
    }
}
Check(formProblems.Count == 0, "every chord has playable forms: " + string.Join("; ", formProblems.Take(5)));
var Asus4 = Chord(9, "sus4");
Check(ChordForms.For(Asus4)[0].Text == "x02230" && ChordForms.For(C)[0].Text == "x32010", "open forms come first");
Check(ChordForms.For(F).Any(f => f.Text == "133211") && ChordForms.For(F)[0].Text == "133211", "F: barre form");
Check(ChordForms.For(Chord(11, "m"))[0].Text == "x24432", "Bm: A-form barre first");
Check(ChordForms.For(new ChordResult(0, catalog[""], 4, 1))[0].Text == "x32010", "slash bass ignored");
Check(ChordForms.For(noChord).Count == 0, "N.C. has no form");
Check(ChordForm.Parse("x-12-14-14-13-x").Text == "x-12-14-14-13-x" && ChordForm.Parse("x02230").FretOn(5) is null
    && ChordForm.Parse("x02230").FretOn(1) == 3, "form text and string order");

// ---------- Easy forms (かんたんコード) ----------
string? Easy(int root, string symbol) => EasyChordForms.For(new ChordResult(root, catalog[symbol], null, 1))?.Text;
Check(Easy(5, "") == "xx321x" && Easy(10, "") == "xx0331" && Easy(7, "m") == "xx0333", $"easy F / Bb / Gm: {Easy(5, "")} {Easy(10, "")} {Easy(7, "m")}");
Check(Easy(0, "") is null && Easy(2, "m") is null && Easy(11, "7") is null && Easy(5, "5") is null && EasyChordForms.For(noChord) is null,
    "open chords, power chords and N.C. have no easy form");
Check(ChordForm.Parse("133211").IsBarre && ChordForm.Parse("x24432").IsBarre && !ChordForm.Parse("x32010").IsBarre
    && !ChordForm.Parse("022000").IsBarre && !ChordForm.Parse("xxx333").IsBarre && !ChordForm.Parse("x0222x").IsBarre, "barre or not");
var easyProblems = new List<string>();
foreach (var type in catalog.Types)
{
    var row = new List<string>();
    for (int root = 0; root < 12; root++)
    {
        var chord = new ChordResult(root, type, null, 1);
        var easy = EasyChordForms.For(chord);
        row.Add(easy?.Text ?? "-");
        if (type.Symbol is "" or "m" && easy is null && !ChordForms.For(chord)[0].Frets.Contains(0)) easyProblems.Add($"{chord.Name}: none");
        if (easy is null) continue;
        var strings = Enumerable.Range(0, 6).Where(s => easy.FretOn(s) is not null).ToList();
        var sounding = strings.Select(s => PitchClasses.Of(Fretboard.StandardTuning[s] + easy.FretOn(s)!.Value)).ToHashSet();
        if (!sounding.SetEquals(Fretboard.ChordTones(chord))) easyProblems.Add($"{chord.Name} {easy}: other notes");
        if (easy.FrettedCount > 3 || easy.IsBarre || easy.MaxFret - easy.MinFret > 2) easyProblems.Add($"{chord.Name} {easy}: not easy");
        if (strings[^1] - strings[0] != strings.Count - 1) easyProblems.Add($"{chord.Name} {easy}: muted string in between");
    }
    Console.WriteLine($"  easy {type.Symbol,-6} {string.Join(" ", row)}");
}
Check(easyProblems.Count == 0, "easy forms keep every note and need no barre: " + string.Join("; ", easyProblems.Take(5)));
Check(!new ChordDetection.App.Services.ChordPageSettings().ShowEasyChords
    && System.Text.Json.JsonSerializer.Deserialize<ChordDetection.App.Services.ChordPageSettings>(System.Text.Json.JsonSerializer.Serialize(
        new ChordDetection.App.Services.ChordPageSettings { ShowEasyChords = true }))!.ShowEasyChords, "かんたんコード is off by default and kept");

var asus4Marks = Fretboard.ChordFormMarks(ChordForm.Parse("x02230"), Asus4);
Check(asus4Marks.Single(m => m.StringIndex == 4 && m.Fret == 0).Kind == FretMarkKind.FormRoot, "Asus4: open 5th string is the root");
Check(!asus4Marks.Any(m => m.StringIndex == 5 && (m.Kind is FretMarkKind.FormRoot or FretMarkKind.FormTone || m.Fret == 0)), "Asus4: 6th string muted, nothing on its open string");
Check(asus4Marks.Single(m => m.StringIndex == 0 && m.Fret == 0).Kind == FretMarkKind.FormTone, "Asus4: open 1st string E is fretted in the form");
Check(asus4Marks.Single(m => m.StringIndex == 2 && m.Fret == 2).Kind == FretMarkKind.FormRoot
    && asus4Marks.Single(m => m.StringIndex == 5 && m.Fret == 5).Kind == FretMarkKind.OtherRoot, "Asus4: A on the 6th string 5th fret is another root");
Check(asus4Marks.Count(m => m.Kind is FretMarkKind.FormRoot or FretMarkKind.FormTone) == 5, "Asus4: five fretted notes");
var capoMarks = Fretboard.ChordFormMarks(ChordForm.Parse("x02230"), Chord(11, "sus4"), capo: 2);
Check(capoMarks.Where(m => m.Kind is FretMarkKind.FormRoot or FretMarkKind.FormTone).Select(m => (m.StringIndex, m.Fret)).Order()
    .SequenceEqual(new[] { (0, 2), (1, 5), (2, 4), (3, 4), (4, 2) }.Order()), "capo 2 moves the form up 2 frets");
Check(capoMarks.All(m => m.Fret >= 2), "no dots below the capo (chord form)");

// ---------- confidence (確からしさ) and candidates ----------
var classifier = new RuleBasedChordClassifier();
string Pct(ChordResult r) => string.Join(" / ", r.Candidates.Take(4).Select(c => $"{c.Chord.Name} {c.Probability:P0}"));
var a7sus4 = classifier.Classify(PitchClassProfile.FromPitches(45, 50, 52, 55, 57)); // A2 D3 E3 G3 A3
Console.WriteLine($"  A2 D3 E3 G3 A3 → {a7sus4.Name} {a7sus4.Confidence:P0}  [{Pct(a7sus4)}]");
Check(a7sus4.Name == "A7sus4", "A D E G with A in the bass is A7sus4");
Check(a7sus4.Candidates.Take(3).Any(c => c.Chord.Name == "Asus4"), "Asus4 is among the top 3 candidates");
Check(a7sus4.Candidates[0].Chord.Name == a7sus4.Name, "first candidate is the chord itself");
Check(a7sus4.Candidates.Sum(c => c.Probability) <= 1 + 1e-9
    && a7sus4.Candidates.Zip(a7sus4.Candidates.Skip(1)).All(p => p.First.Probability >= p.Second.Probability - 1e-12), "probabilities sum to at most 1, high to low");

var clearC = classifier.Classify(PitchClassProfile.FromPitches(48, 52, 55, 60));
Console.WriteLine($"  C3 E3 G3 C4 → {clearC.Name} {clearC.Confidence:P0}  [{Pct(clearC)}]");
Check(clearC.Name == "C" && clearC.Confidence >= 0.7, "a plain C triad is confident");
var c6 = classifier.Classify(PitchClassProfile.FromPitches(48, 52, 55, 57));
Console.WriteLine($"  C3 E3 G3 A3 → {c6.Name} {c6.Confidence:P0}  [{Pct(c6)}]");
Check(c6.Name == "C6" && c6.Candidates[1].Chord.Name == "Am7/C" && c6.Candidates[1].Probability > 0.15, "C6 and Am7/C (same notes) are both candidates");
Check(ChordConfidence.Of([new(C, 0.45), new(Am, 0.44)]) < 0.45 * 0.65, "a close runner-up lowers the confidence");
Check(Math.Abs(ChordConfidence.Of([new(C, 0.8), new(Am, 0.1)]) - 0.8) < 1e-12, "a clear lead keeps the probability");
Check(classifier.Classify(PitchClassProfile.FromPitches(48)).Confidence is null, "N.C. has no confidence");

var simplifier = new ChordSimplifier();
var basic = simplifier.Simplify(a7sus4, DisplayLevel.Basic);
Console.WriteLine($"  basic → {basic.Name} {basic.Confidence:P0}  [{Pct(basic)}]");
Check(basic.Name == "A" && basic.Candidates[0].Chord.Name == "A", "basic level shows A first");
Check(basic.Candidates.Count(c => c.Chord.Name == "A") == 1, "same simplified names are merged");
Check(basic.Candidates[0].Probability >= a7sus4.Candidates.Where(c => c.Chord.Root == 9 && c.Chord.Type!.Symbol is "7sus4" or "sus4").Sum(c => c.Probability) - 1e-9,
    "A collects the probabilities of A7sus4 and Asus4");
var kept = simplifier.Simplify(a7sus4, DisplayLevel.Basic, new HashSet<string> { "7sus4", "sus4" });
Check(kept.Name == "A7sus4" && kept.Candidates.Any(c => c.Chord.Name == "Asus4"), "symbols kept by alsoShown stay separate candidates");

var up2 = Transposer.Transpose(a7sus4, 2);
Check(up2.Name == "B7sus4" && up2.Candidates[0].Chord.Name == "B7sus4" && up2.Candidates.Any(c => c.Chord.Name == "Bsus4"), "candidates are transposed too");

var merged = simplifier.SimplifyTimeline(
    [new DetectedChord(0, 1, clearC, null!), new DetectedChord(1, 4, c6 with { Type = catalog[""], Root = 0 }, null!)], DisplayLevel.Basic);
Check(merged.Count == 1 && merged[0].Chord.Confidence is { } mc
    && Math.Abs(mc - (simplifier.Simplify(clearC, DisplayLevel.Basic).Confidence!.Value * 1 + simplifier.Simplify(c6 with { Type = catalog[""], Root = 0 }, DisplayLevel.Basic).Confidence!.Value * 3) / 4) < 1e-9,
    "merged chords average their confidence by duration");

// ---------- harmonic filter: fifth overtones (3rd harmonic) ----------
var hf = new HarmonicFilter();
SegmentNote N(int pitch, double weight) => new(pitch, weight, 1);
var withOvertone = hf.Apply([N(48, 1), N(52, 1), N(55, 1), N(71, 0.5)]); // C3 E3 G3 + B4 = E3 + 19
Check(withOvertone.Single(n => n.Pitch == 71).Weight < 0.5, "a lone B4 a 12th above E3 is weakened as an overtone");
var cmaj7 = hf.Apply([N(48, 1), N(55, 1), N(59, 1), N(64, 1)]); // C3 G3 B3 E4: B played as a note
Check(cmaj7.All(n => n.Weight == 1), "Cmaj7 with a fretted B is left alone");
var realFifth = hf.Apply([N(48, 1), N(55, 1), N(67, 0.8)]); // C3 G3 + G4 (C3 + 19, but G is also played)
Check(realFifth.Single(n => n.Pitch == 67).Weight == 0.8, "a fifth also played lower is kept");
var profileC = new PitchClassProfile(
    [.. Enumerable.Range(0, 12).Select(pc => withOvertone.Where(n => n.Pitch % 12 == pc).Select(n => n.Weight).DefaultIfEmpty(0).Max())], 48);
Check(classifier.Classify(profileC).Name == "C", "with the overtone weakened the chord stays C (not CM7)");

// ---------- context (前後のつながり) and key ----------
var refiner = new ChordSequenceRefiner();
ChordResult WithCandidates(params (ChordResult Chord, double P)[] cands) =>
    cands[0].Chord with { Candidates = [.. cands.Select(c => new ChordCandidate(c.Chord, c.P))], Confidence = cands[0].P };
DetectedChord Seg(double start, double end, ChordResult chord) => new(start, end, chord, null!);
var Em = Chord(4, "m");
var flicker = refiner.Refine([
    Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
    Seg(1, 2, WithCandidates((C, 0.9), (Am, 0.05))),
    Seg(2, 2.5, WithCandidates((Em, 0.5), (C, 0.4))),
    Seg(2.5, 3.5, WithCandidates((C, 0.9), (Am, 0.05))),
]);
Console.WriteLine($"  C C (Em 50% / C 40%) C → {string.Join(" ", flicker.Select(c => $"{c.Chord.Name}:{c.Chord.Confidence:P0}"))}");
Check(flicker[2].Chord.Name == "C", "a lone Em between Cs that also heard C becomes C");
Check(flicker.All(c => c.Chord.Candidates[0].Chord.Name == c.Chord.Name
    && c.Chord.Candidates.Sum(x => x.Probability) <= 1 + 1e-9), "refined candidates start with the chosen chord and sum to at most 1");
var clearChange = refiner.Refine([
    Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
    Seg(1, 2, WithCandidates((G, 0.9), (Em, 0.05))),
]);
Check(clearChange[0].Chord.Name == "C" && clearChange[1].Chord.Name == "G", "a clear change is kept");
var apart = refiner.Refine([
    Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
    Seg(5, 5.5, WithCandidates((Em, 0.5), (C, 0.4))),
]);
Check(apart[1].Chord.Name == "Em", "a long silence breaks the chain");
var C6 = Chord(0, "6"); var Am7C = new ChordResult(9, catalog["m7"], 0, 1);
var torn = WithCandidates((Chord(0, "aug"), 0.45), (Am, 0.44));
var inA = refiner.Refine([Seg(0, 1, torn)], new MusicKey(9, true));
Console.WriteLine($"  Caug 45% / Am 44% in key Am → {inA[0].Chord.Name} {inA[0].Chord.Confidence:P0}");
Check(inA[0].Chord.Name == "Am", "with the key Am, the diatonic Am wins over Caug");
Check(refiner.Refine([Seg(0, 1, torn)])[0].Chord.Name == "Caug", "without a key the order is unchanged");
Check(ChordSequenceRefiner.IsDiatonic(Chord(4), new MusicKey(9, true), Scale.PitchClassesOf(new MusicKey(9, true), ScaleType.NaturalMinor)),
    "E (Ⅴ) counts as diatonic in A minor");
Check(!ChordSequenceRefiner.IsDiatonic(Chord(2), new MusicKey(0, false), Scale.PitchClassesOf(new MusicKey(0, false), ScaleType.Major)),
    "D major is not diatonic in C");

// ---------- tuning correction ----------
Check(Tuning.RetunedSampleRate(44100, 442) == 43900 && Math.Abs(Tuning.TimeFactor(44100, 442) - 43900.0 / 44100) < 1e-12, "442 Hz: declare 43,900 Hz");
Check(Tuning.RetunedSampleRate(44100, 440) == 44100 && Tuning.TimeFactor(48000, 440) == 1, "440 Hz: unchanged");
var scaled = new ChordDetection.Core.ChordAnalysis(
    [new NoteEvent(1, 2, 60, 1)], [Seg(1, 2, C) with { Segment = new ChordDetection.Core.Segmentation.NoteSegment(1, 2, [], 60) }], 10).ScaleTime(0.5);
Check(scaled.DurationSeconds == 5 && scaled.Notes[0].StartSeconds == 0.5 && scaled.Chords[0].EndSeconds == 1
    && scaled.Chords[0].Segment.EndSeconds == 1, "ScaleTime moves notes, chords, segments and the duration");

// ---------- detection sensitivity (検出の感度) ----------
var strictDecoder = DetectionProfiles.Decoder(DetectionSensitivity.Strict);
var normalDecoder = DetectionProfiles.Decoder(DetectionSensitivity.Normal);
var looseDecoder = DetectionProfiles.Decoder(DetectionSensitivity.Loose);
Check(strictDecoder.FrameThreshold > normalDecoder.FrameThreshold && normalDecoder.FrameThreshold > looseDecoder.FrameThreshold,
    "frame thresholds: strict > normal > loose");
Check(strictDecoder.MelodiaTrick && strictDecoder.InferOnsets && strictDecoder.MaxFrequencyHz == 700,
    "strict keeps the note recovery (turning it off lost chord tones on the reference set) and drops overtones above E5");
Check(new[] { strictDecoder, normalDecoder, looseDecoder }.All(d => d.MinFrequencyHz == DetectionProfiles.LowCutHz), "every profile cuts below E2");
Check(DetectionProfiles.Segmenter(DetectionSensitivity.Strict).MinAmplitude >= DetectionProfiles.Segmenter(DetectionSensitivity.Normal).MinAmplitude
    && DetectionProfiles.Scoring(DetectionSensitivity.Strict).PresenceThreshold > DetectionProfiles.Scoring(DetectionSensitivity.Normal).PresenceThreshold,
    "strict ignores quiet / faint notes more than normal");
Check(looseDecoder.FrameThreshold == NoteDecoderOptions.ToneShaped.FrameThreshold
    && DetectionProfiles.Segmenter(DetectionSensitivity.Loose) == NoteSegmenterOptions.ToneShaped, "loose is the former tone-shaped setting");
var faintB = new PitchClassProfile([1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0, 0.15], 48); // C E G + faint B
string Judge(DetectionSensitivity s) => new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(s)).Classify(faintB).Name;
Console.WriteLine($"  C E G + faint B → normal {Judge(DetectionSensitivity.Normal)}, strict {Judge(DetectionSensitivity.Strict)}");
Check(Judge(DetectionSensitivity.Normal) == "CM7" && Judge(DetectionSensitivity.Strict) == "C", "strict ignores a faint note that makes normal read CM7");

// ---------- detected notes shown as the chord decision counted them ----------
// A2 D3 B3 played; E4 (A2 + 19, 3rd harmonic) and G5 (A2 + 34, 7th harmonic) are overtones of A.
var abd = new NoteSegment(0, 1, [N(45, 1), N(50, 1), N(59, 1), N(64, 0.5), N(79, 0.4)], 45);
var counted = PitchClassProfile.CountedPitches(abd, new HarmonicFilter(), 0.15).ToList();
Console.WriteLine($"  A2 D3 B3 + E4 G5 overtones → shown {string.Join(" ", counted.Select(PitchClasses.MidiName))}");
Check(counted.SequenceEqual([45, 50, 59]), "overtones E4 and G5 are not shown, A D B are");
Check(PitchClassProfile.CountedPitches(abd, null, 0.15).Count() == 5, "without the filter every note is shown");
Check(PitchClassProfile.CountedPitches(new NoteSegment(0, 1, [N(45, 1), N(50, 0.2)], 45), null, 0.25).SequenceEqual([45]),
    "a note below the presence threshold (strict) is not shown");

// ---------- pitches heard by the model without a note (ActivationEvidence) ----------
{
    int bins = ChordDetection.Core.BasicPitchConstants.NoteBins, fps = ChordDetection.Core.BasicPitchConstants.FramesPerSecond;
    var act = new float[fps * bins];
    void Hear(int pitch, float p) { for (int t = 0; t < fps; t++) act[t * bins + pitch - 21] = p; }
    Hear(59, 0.3f);  // B3 heard at 0.3 for the whole second: below frame 0.4, never a note
    Hear(64, 0.9f);  // E4: also a (ringing, weakened) note of the segment
    Hear(30, 0.9f);  // F#1: below the low cut
    var activations = new NoteActivations(act, new float[fps * bins]);
    var seg = new NoteSegment(0, 1, [N(48, 0.9), N(55, 0.9), N(64, 0.1)], 48); // C3 G3 + E4 ringing on (weakened)
    var evidence = new ActivationEvidence(new ActivationEvidenceOptions { Weight = 0.5, MinMeanActivation = 0.15 });
    var (minBin, maxBin) = new NoteDecoder(DetectionProfiles.Decoder(DetectionSensitivity.Normal)).PitchBinRange;
    var augmented = evidence.Augment(seg, activations, 0, minBin, maxBin);
    Console.WriteLine($"  C3 G3 E4(ringing) + model B3 0.3 → {string.Join(" ", augmented.Notes.Select(n => $"{PitchClasses.MidiName(n.Pitch)}:{n.Weight:0.00}"))}");
    var b3 = augmented.Notes.SingleOrDefault(n => n.Pitch == 59);
    Check(b3 is not null && Math.Abs(b3.Weight - 0.5 * 0.3 * fps * 256.0 / 22050) < 0.01, "a 7th heard only by the model (0.3) is added with weight 0.5 × 0.3 × length");
    Check(augmented.Notes.Single(n => n.Pitch == 64).Weight == 0.1, "a note ringing on from the previous chord is not strengthened by the model output");
    Check(augmented.Notes.All(n => n.Pitch != 30) && augmented.BassPitch == 48, "pitches below the low cut are not added and the bass stays");
    Check(new ActivationEvidence(new ActivationEvidenceOptions { Weight = 0 }).Augment(seg, activations) == seg, "weight 0 turns it off");
    var cOnly = new NoteSegment(0, 1, [N(48, 0.9), N(52, 0.9), N(55, 0.9)], 48);
    var scoringN = DetectionProfiles.Scoring(DetectionSensitivity.Normal);
    string Read(NoteSegment s) => new RuleBasedChordClassifier(null, scoringN).Classify(PitchClassProfile.FromSegment(s, new HarmonicFilter())).Name;
    Console.WriteLine($"  C3 E3 G3 → {Read(cOnly)}; with the model's B3 → {Read(evidence.Augment(cOnly, activations, 0, minBin, maxBin))}");
    Check(Read(cOnly) == "C" && Read(evidence.Augment(cOnly, activations, 0, minBin, maxBin)) == "CM7", "the model's weak B3 turns C into CM7");
    Check(ActivationEvidence.SecondsToFrame(0) == 0 && ChordDetection.Core.BasicPitchConstants.FrameToSeconds(ActivationEvidence.SecondsToFrame(5.0)) >= 5.0
        && ChordDetection.Core.BasicPitchConstants.FrameToSeconds(ActivationEvidence.SecondsToFrame(5.0) - 1) < 5.0, "seconds → first frame at or after it");
}

// ---------- importance of chord tones (ToneRoleWeights) ----------
Check(RuleBasedChordClassifier.RoleOf(catalog["m"], 3) == ToneRole.Third && RuleBasedChordClassifier.RoleOf(catalog["7"], 7) == ToneRole.Fifth
    && RuleBasedChordClassifier.RoleOf(catalog["7"], 10) == ToneRole.Seventh, "roles: m3 = 3rd, 5th, ♭7 = 7th");
Check(RuleBasedChordClassifier.RoleOf(catalog["sus4"], 5) == ToneRole.Third && RuleBasedChordClassifier.RoleOf(catalog["sus4"], 7) == ToneRole.Fifth
    && RuleBasedChordClassifier.RoleOf(catalog["add9"], 2) == ToneRole.Tension, "roles: the 4th of sus4 replaces the 3rd, the 9th of add9 is a tension");
Check(RuleBasedChordClassifier.RoleOf(catalog["5"], 7) == ToneRole.Root, "roles: the 5th of a power chord counts like the root");
{
    var weighted = new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(DetectionSensitivity.Normal));
    Check(weighted.Classify(PitchClassProfile.FromPitches(40, 47, 52)).Name == "E5", "with the tone weights a power chord is still E5 (not N.C.)");
    Check(weighted.Classify(PitchClassProfile.FromPitches(45, 52, 57, 60)).Name == "Am" && weighted.Classify(PitchClassProfile.FromPitches(45, 52, 57, 61)).Name == "A",
        "with the tone weights the 3rd decides Am / A");
    var equalRoles = new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(DetectionSensitivity.Normal) with { Roles = new() });
    var noThird = PitchClassProfile.FromPitches(48, 55);
    Check(weighted.Score(noThird, 0, catalog[""]) < equalRoles.Score(noThird, 0, catalog[""]), "a missing 3rd costs more than before");
}

// ---------- fewer chord changes (short segments and short chords) ----------
{
    var r = new ChordSequenceRefiner();
    var lone = r.Refine([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 1.3, WithCandidates((Em, 0.9), (C, 0.08))),
        Seg(1.3, 2.3, WithCandidates((C, 0.9), (Am, 0.05))),
    ]);
    Console.WriteLine($"  C (0.3 s: Em 90% / C 8%) C → {string.Join(" ", lone.Select(c => $"{c.Chord.Name}:{c.Chord.Confidence:P0}"))}");
    Check(lone[1].Chord.Name == "C", "a 0.3 s chord between Cs that also heard C becomes C");
    var noCandidate = r.Refine([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 1.3, WithCandidates((Em, 0.9), (G, 0.08))),
        Seg(1.3, 2.3, WithCandidates((C, 0.9), (Am, 0.05))),
    ]);
    Check(noCandidate[1].Chord.Name == "Em", "a short chord is never changed to a chord it did not hear");
    var off = new ChordSequenceRefiner(new ChordSequenceOptions { ChangePenalty = 1.0, ShortSegmentSeconds = 0, MinChordSeconds = 0 });
    var longEm = new[]
    {
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 2, WithCandidates((Em, 0.95), (C, 0.03))),
        Seg(2, 3, WithCandidates((C, 0.9), (Am, 0.05))),
    };
    Check(r.Refine(longEm)[1].Chord.Name == "Em" && off.Refine(longEm)[1].Chord.Name == "Em", "a clearly heard 1 s chord stays");
    var shortTorn = new[]
    {
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 1.2, WithCandidates((Em, 0.7), (C, 0.25))),
        Seg(1.2, 2.2, WithCandidates((G, 0.9), (Em, 0.05))),
    };
    var withShort = new ChordSequenceRefiner(new ChordSequenceOptions { MinChordSeconds = 0 }).Refine(shortTorn);
    var withoutShort = new ChordSequenceRefiner(new ChordSequenceOptions { MinChordSeconds = 0, ShortSegmentSeconds = 0 }).Refine(shortTorn);
    Console.WriteLine($"  C (0.2 s: Em 70% / C 25%) G → short on {withShort[1].Chord.Name}:{withShort[1].Chord.Confidence:P0}, off {withoutShort[1].Chord.Name}:{withoutShort[1].Chord.Confidence:P0}");
    double PofC(IReadOnlyList<DetectedChord> r) => r[1].Chord.Candidates.First(c => c.Chord.Name == "C").Probability;
    Check(PofC(withShort) > PofC(withoutShort), "a 0.2 s segment counts less, so the neighbouring C weighs more");
}

// ---------- brush / mute strokes (StrokeQuality) ----------
{
    const int sr = ChordDetection.Core.BasicPitchConstants.SampleRate;
    var sq = new ChordDetection.Core.Signal.StrokeQuality();
    // Three strings (A3 C4 E4) with harmonics dying over 2 s.
    float[] Tone(double seconds, double decaySeconds, params int[] midi)
    {
        var x = new float[(int)(seconds * sr)];
        for (int i = 0; i < x.Length; i++)
        {
            double t = (double)i / sr, v = 0;
            foreach (int m in midi)
                for (int k = 1; k <= 4; k++) v += Math.Sin(2 * Math.PI * 440 * Math.Pow(2, (m - 69) / 12.0) * k * t) / k;
            x[i] = (float)(0.1 * v * Math.Exp(-t / decaySeconds));
        }
        return x;
    }
    float[] Noise(double seconds, double burstSeconds, int seed)
    {
        var rng = new Random(seed);
        var x = new float[(int)(seconds * sr)];
        for (int i = 0; i < (int)(burstSeconds * sr); i++) x[i] = (float)((rng.NextDouble() * 2 - 1) * 0.5 * Math.Exp(-i / (0.01 * sr)));
        return x;
    }
    var tone = Tone(2, 2 / 6.9, 57, 60, 64); // −60 dB after 2 s
    var toneQ = sq.Measure(0, 2, tone, 0, null);
    Console.WriteLine($"  A C E dying over 2 s → decay {toneQ.DecayDb:0.0} dB, flatness {toneQ.Flatness:0.00}, harmonicity {toneQ.Harmonicity:0.00}, reliability {toneQ.Reliability:0.00}");
    Check(toneQ.Reliability >= 0.9 && !toneQ.IsBrushing, "a ringing A C E chord is not a brush stroke");
    var noiseQ = sq.Measure(0, 0.5, Noise(0.5, 0.05, 3), 0, null);
    Console.WriteLine($"  50 ms of noise → decay {noiseQ.DecayDb:0.0} dB, flatness {noiseQ.Flatness:0.00}, harmonicity {noiseQ.Harmonicity:0.00}, reliability {noiseQ.Reliability:0.00}");
    Check(noiseQ.Reliability == 0 && noiseQ.IsBrushing, "50 ms of white noise dying at once is a brush stroke");
    Check(sq.Measure(0, 0.02, tone, 0, null).Reliability == 0, "a 20 ms segment counts as a brush stroke");

    // Distorted strings heard weakly by the model (0.3): 緩め must not take them for brush strokes.
    var driven = tone.Select(v => (float)Math.Tanh(8 * v)).ToArray();
    int fps = ChordDetection.Core.BasicPitchConstants.FramesPerSecond, nb = ChordDetection.Core.BasicPitchConstants.NoteBins;
    var weakFrames = new float[2 * fps * nb];
    var weakOnsets = new float[2 * fps * nb];
    foreach (int m in new[] { 57, 60, 64 })
        for (int t = 0; t < 2 * fps; t++) { weakFrames[t * nb + m - 21] = 0.3f; if (t < 3) weakOnsets[t * nb + m - 21] = 0.3f; }
    var weak = new NoteActivations(weakFrames, weakOnsets);
    var drivenNormal = sq.Measure(0, 2, driven, 0, weak);
    var drivenLoose = new ChordDetection.Core.Signal.StrokeQuality(DetectionProfiles.StrokeQuality(DetectionSensitivity.Loose)).Measure(0, 2, driven, 0, weak);
    Console.WriteLine($"  distorted A C E, model 0.3 → normal {drivenNormal.Reliability:0.00} (votes {drivenNormal.Votes:0.00}), loose {drivenLoose.Reliability:0.00} (votes {drivenLoose.Votes:0.00})");
    Check(drivenLoose.Reliability >= 0.5 && drivenLoose.Votes < drivenNormal.Votes, "loose does not take a weakly heard distorted chord for a brush stroke");

    // Am, brush, brush, Am, G: the brush strokes (strings muted, noise only) continue Am.
    var sequenceAudio = new float[(int)(4.0 * sr)];
    void Put(float[] src, double at, double length)
    {
        int n = Math.Min(src.Length, (int)(length * sr));
        for (int i = 0; i < n; i++) sequenceAudio[(int)(at * sr) + i] += src[i];
    }
    Put(Tone(1, 2, 45, 52, 57, 60, 64), 0, 0.98);
    Put(Noise(0.5, 0.05, 5), 1.0, 0.5);
    Put(Noise(0.5, 0.05, 6), 1.5, 0.5);
    Put(Tone(1, 2, 45, 52, 57, 60, 64), 2.0, 1.0);
    Put(Tone(1, 2, 43, 47, 50, 55, 59, 67), 3.0, 1.0);
    var sequenceNotes = new List<NoteEvent>();
    foreach (int m in new[] { 45, 52, 57, 60, 64 }) { sequenceNotes.Add(new NoteEvent(0, 0.98, m, 0.8)); sequenceNotes.Add(new NoteEvent(2.0, 3.0, m, 0.8)); }
    foreach (int m in new[] { 43, 47, 50, 55, 59, 67 }) sequenceNotes.Add(new NoteEvent(3.0, 4.0, m, 0.8));
    sequenceNotes.Add(new NoteEvent(1.0, 1.2, 54, 0.5)); // the model hears F#3 and B2 in the noise
    sequenceNotes.Add(new NoteEvent(1.0, 1.2, 66, 0.5));
    sequenceNotes.Add(new NoteEvent(1.5, 1.7, 47, 0.5));
    sequenceNotes.Add(new NoteEvent(1.5, 1.7, 62, 0.5));
    ChordDetectionService Service(ChordDetection.Core.Signal.StrokeQualityOptions? q) => new(new SilentModel(),
        decoder: new NoteDecoder(DetectionProfiles.Decoder(DetectionSensitivity.Normal)),
        segmenter: new NoteSegmenter(DetectionProfiles.Segmenter(DetectionSensitivity.Normal)),
        classifier: new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(DetectionSensitivity.Normal)),
        strokeQuality: q);
    string Line(IEnumerable<DetectedChord> cs) => string.Join(" ", cs.Select(c => $"{c.StartSeconds:0.0}-{c.EndSeconds:0.0}:{c.Chord.Name}"));
    var before = Service(null).AnalyzeNotes(sequenceNotes, 4, null, 0, sequenceAudio);
    var after = Service(new ChordDetection.Core.Signal.StrokeQualityOptions()).AnalyzeNotes(sequenceNotes, 4, null, 0, sequenceAudio);
    Console.WriteLine($"  Am brush brush Am G → before {Line(before.Chords)}");
    Console.WriteLine($"                       after  {Line(after.Chords)}");
    Check(before.Chords.Count == 5, "without the stroke check every stroke is a segment of its own");
    var shown = new ChordStabilizer().Stabilize(new ChordSequenceRefiner().Refine(after.Chords));
    var runs = shown.Where(c => !c.Chord.IsNoChord).Select(c => c.Chord.NameWithoutBass).Aggregate(new List<string>(), (l, n) => { if (l.Count == 0 || l[^1] != n) l.Add(n); return l; });
    Console.WriteLine($"                       shown  {Line(shown)}");
    Check(after.Chords.Count == 3 && runs.SequenceEqual(["Am", "G"]), "the brush strokes continue Am: Am, Am, G → shown as Am, G");
    Check(shown.Zip(shown.Skip(1)).All(p => Math.Abs(p.First.EndSeconds - p.Second.StartSeconds) < 1e-9), "the shown chords leave no hole where the brush strokes were");

    // A brush stroke at the very start is N.C.
    var leading = new float[(int)(2.0 * sr)];
    Array.Copy(Noise(0.5, 0.05, 7), leading, (int)(0.5 * sr));
    var toneAm = Tone(1, 2, 45, 52, 57, 60, 64);
    Array.Copy(toneAm, 0, leading, (int)(0.6 * sr), toneAm.Length);
    var leadNotes = new List<NoteEvent> { new(0, 0.2, 54, 0.5), new(0, 0.2, 66, 0.5) };
    foreach (int m in new[] { 45, 52, 57, 60, 64 }) leadNotes.Add(new NoteEvent(0.6, 1.6, m, 0.8));
    var lead = Service(new ChordDetection.Core.Signal.StrokeQualityOptions()).AnalyzeNotes(leadNotes, 2, null, 0, leading);
    Console.WriteLine($"  brush at the start, Am → {Line(lead.Chords)}");
    Check(lead.Chords[0].Chord.IsNoChord && lead.Chords[^1].Chord.Name == "Am", "a brush stroke at the start is N.C.");

    // Everything off: exactly the former result.
    var offService = Service(new ChordDetection.Core.Signal.StrokeQualityOptions { Enabled = false }).AnalyzeNotes(sequenceNotes, 4, null, 0, sequenceAudio);
    Check(Line(offService.Chords) == Line(before.Chords) && offService.Chords.All(c => c.Segment.Quality is null), "stroke check off = the former segments");
    var offStabilizer = new ChordStabilizer(new ChordStabilizerOptions { HoldEnabled = false, HysteresisEnabled = false, FillGapSeconds = 0 });
    var refinedBefore = new ChordSequenceRefiner().Refine(before.Chords);
    Check(Line(offStabilizer.Stabilize(refinedBefore)) == Line(refinedBefore), "stabiliser off = the refined result unchanged");
    var withoutReliability = new ChordSequenceRefiner(new ChordSequenceOptions { UseStrokeReliability = false });
    Check(Line(withoutReliability.Refine(before.Chords)) == Line(refinedBefore), "unmeasured segments are refined as before");
}

// ---------- reliability in the context step, 判定保留 and ヒステリシス ----------
{
    var noisySegment = new NoteSegment(0, 1, [], null) { Quality = new ChordDetection.Core.Signal.StrokeQualityInfo(0, 3, -60, 0.5, 0.1, 0.2, 0.99) };
    var lone = new ChordSequenceRefiner().Refine([new DetectedChord(0, 1, WithCandidates((Em, 0.7), (C, 0.2), (G, 0.05)), noisySegment)]);
    var ps = lone[0].Chord.Candidates.Select(c => c.Probability).ToList();
    Console.WriteLine($"  brush stroke (reliability 0) with Em 70% / C 20% / G 5% → {string.Join(" / ", lone[0].Chord.Candidates.Select(c => $"{c.Chord.Name} {c.Probability:P0}"))}");
    Check(ps.Max() - ps.Min() < 1e-9, "a brush stroke's candidates all get the same probability in the context step");

    var st = new ChordStabilizer();
    var doubtful = st.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 2, WithCandidates((Em, 0.32), (C, 0.30), (G, 0.2)) with { Confidence = 0.25 }),
    ]);
    Check(doubtful[1].Chord.Name == "C", "判定保留: a doubtful segment that also heard C keeps C");
    var unheard = st.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 2, WithCandidates((Em, 0.32), (G, 0.30)) with { Confidence = 0.25 }),
    ]);
    Check(unheard[1].Chord.Name == "Em", "判定保留: a segment that did not hear C at all follows the sound");
    var close = st.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 2, WithCandidates((Am, 0.50), (C, 0.40))),
    ]);
    var clear = st.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 2, WithCandidates((Am, 0.70), (C, 0.20))),
    ]);
    Console.WriteLine($"  C then (Am 50% / C 40%) → {close[1].Chord.Name}; C then (Am 70% / C 20%) → {clear[1].Chord.Name}");
    Check(close[1].Chord.Name == "C" && clear[1].Chord.Name == "Am", "ヒステリシス: a lead under 15 points keeps C, a clear lead changes");
    var twice = new ChordStabilizer(new ChordStabilizerOptions { MinSwitchSegments = 2 });
    var once = twice.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 1.5, WithCandidates((Am, 0.8), (C, 0.1))),
        Seg(1.5, 2.5, WithCandidates((C, 0.9), (Am, 0.05))),
    ]);
    var lasting = twice.Stabilize([
        Seg(0, 1, WithCandidates((C, 0.9), (Am, 0.05))),
        Seg(1, 1.5, WithCandidates((Am, 0.8), (C, 0.1))),
        Seg(1.5, 2.5, WithCandidates((Am, 0.9), (C, 0.05))),
    ]);
    Check(once[1].Chord.Name == "C" && lasting[1].Chord.Name == "Am" && lasting[1].StartSeconds == 1,
        "2 segments in a row: a lone Am stays C, a lasting Am changes at its first segment (no delay)");
}

// ---------- timeline metrics (正解率・誤検出・ちらつき・遅れ) ----------
{
    var labels = new List<ChordDetection.Core.Evaluation.ChordLabel> { new(0, 1, noChord), new(1, 3, C), new(3, 5, G) };
    var detected = new List<DetectedChord>
    {
        Seg(0.5, 1.0, Am),   // a chord where the answer is N.C.
        Seg(1.0, 2.0, C), Seg(2.0, 2.5, Em), Seg(2.5, 3.1, C), // one flicker to Em and back
        Seg(3.1, 5.0, G),    // the change comes 100 ms late
    };
    var m = ChordDetection.Core.Evaluation.TimelineEvaluator.Measure(labels, detected, 5, new ChordSimplifier());
    Console.WriteLine($"  metrics: accuracy {m.Accuracy:P1}, false {m.FalseRate:P0}, changes {m.Changes} (true {m.TrueChanges}), latency {m.LatencyMs:0} ms");
    Check(Math.Abs(m.Accuracy - 3.4 / 4) < 0.01, "accuracy: 3.4 of 4 labelled seconds right");
    Check(Math.Abs(m.FalseRate - 0.5) < 0.01, "false detections: a chord over half of the N.C. second");
    Check(m.Changes == 4 && m.TrueChanges == 1 && Math.Abs(m.FlickerPerSecond - 0.8) < 1e-9, "changes: Am→C→Em→C→G = 4 against 1 true change");
    Check(Math.Abs(m.LatencyMs - 100) < 1 && m.Missed == 0, "latency: the G change is 100 ms late");
}

// ---------- beat-wise pipeline (拍ごと・12 音の強さ・HMM) ----------
{
    const int sr = ChordDetection.Core.BasicPitchConstants.SampleRate;
    var bo = new ChordDetection.Core.Beats.BeatChordOptions();
    // A synthetic chord: every tone a sine with its 2nd–5th harmonics added softly.
    void AddChord(float[] x, double from, double to, double amp, params int[] midi)
    {
        for (int i = (int)(from * sr); i < Math.Min(x.Length, (int)(to * sr)); i++)
        {
            double t = (double)i / sr, v = 0;
            foreach (int m in midi)
            {
                double f = 440 * Math.Pow(2, (m - 69) / 12.0);
                v += Math.Sin(2 * Math.PI * f * t);
                for (int k = 2; k <= 5; k++) v += 0.15 * Math.Sin(2 * Math.PI * f * k * t);
            }
            x[i] += (float)(amp * v);
        }
    }
    var grid120 = new BarGrid(120, 4, 0.25);

    // 1. Beats from a known grid.
    var known = ChordDetection.Core.Beats.BeatTimeline.FromBarGrid(grid120, 3.0);
    Console.WriteLine($"  BPM 120, bar 1 at 0.25 s → beats {string.Join(" ", known.Beats.Take(4).Select(b => b.ToString("0.00")))} …");
    Check(known.Beats.Take(4).SequenceEqual([0.25, 0.75, 1.25, 1.75]) && known.Beats.All(b => b >= 0) && known.DownbeatIndex == 0,
        "beats of 120 BPM with bar 1 at 0.25 s: 0.25, 0.75, 1.25 …");

    // 2. Unit = bar: every 4 beats.
    var barUnits = ChordDetection.Core.Beats.BeatTimeline.FromBarGrid(new BarGrid(120, 4, 0), 8).Units(ChordDetection.Core.Beats.BeatUnit.Bar, 8);
    Check(barUnits.Count == 4 && barUnits.All(u => Math.Abs(u.End - u.Start - 2.0) < 1e-9), "unit 1 小節: one unit every 4 beats (2 s at 120 BPM)");
    var halfUnits = ChordDetection.Core.Beats.BeatTimeline.FromBarGrid(new BarGrid(120, 4, 0), 2).Units(ChordDetection.Core.Beats.BeatUnit.HalfBeat, 2);
    Check(halfUnits.Count == 8 && halfUnits.All(u => Math.Abs(u.End - u.Start - 0.25) < 1e-9), "unit 半拍: two units per beat");

    // 3. Median: one very loud noisy frame hardly changes the beat's chroma.
    int nf = 43;
    var times = Enumerable.Range(0, nf).Select(f => f * 0.5 / nf).ToArray();
    double[] Frames(bool spike)
    {
        var c = new double[nf * 12];
        for (int f = 0; f < nf; f++) { c[f * 12 + 0] = 1; c[f * 12 + 4] = 0.8; c[f * 12 + 7] = 0.9; }
        if (spike) for (int pc = 0; pc < 12; pc++) c[20 * 12 + pc] = 50;
        return c;
    }
    var calm = ChordDetection.Core.Beats.BeatAggregator.Aggregate(new(times, Frames(false), new double[nf * 12]), [(0, 0.5)], null, [], null, null, bo)[0];
    var spiky = ChordDetection.Core.Beats.BeatAggregator.Aggregate(new(times, Frames(true), new double[nf * 12]), [(0, 0.5)], null, [], null, null, bo)[0];
    double change = calm.Chroma.Zip(spiky.Chroma).Max(p => Math.Abs(p.First - p.Second));
    Console.WriteLine($"  one frame ×50 louder on all 12 tones → chroma changes by at most {change:0.000}");
    Check(change < 0.01, "a single loud noisy frame hardly moves the beat's chroma (median)");

    // 4. Single chords, from the audio (Cqt) and from model probabilities (BasicPitch).
    var shapes = new (string Name, int[] Midi)[]
    {
        ("C", [48, 52, 55, 60, 64]), ("Am", [45, 52, 57, 60, 64]), ("G", [43, 47, 50, 55, 59, 67]), ("F", [41, 48, 53, 57, 60, 65]), ("E", [40, 47, 52, 56, 59, 64]),
    };
    var cqtPipeline = new ChordDetection.Core.Beats.BeatChordPipeline(bo with { Chroma = ChordDetection.Core.Beats.ChromaSource.Cqt, UseKey = false });
    var bpPipeline = new ChordDetection.Core.Beats.BeatChordPipeline(bo with { UseKey = false });
    string Main(ChordAnalysis a) => a.Chords.Where(c => !c.Chord.IsNoChord).OrderByDescending(c => c.EndSeconds - c.StartSeconds).First().Chord.Name;
    NoteActivations Heard(double seconds, int[] midi, double from = 0)
    {
        int frames = (int)(seconds * ChordDetection.Core.BasicPitchConstants.FramesPerSecond), bins = ChordDetection.Core.BasicPitchConstants.NoteBins;
        var fr = new float[frames * bins];
        for (int t = (int)(from * ChordDetection.Core.BasicPitchConstants.FramesPerSecond); t < frames; t++)
            foreach (int m in midi) fr[t * bins + m - 21] = 0.8f;
        return new NoteActivations(fr, new float[frames * bins]);
    }
    var cqtNames = new List<string>();
    var bpNames = new List<string>();
    foreach (var (name, midi) in shapes)
    {
        var x = new float[(int)(2.25 * sr)];
        AddChord(x, 0.25, 2.25, 0.05, midi);
        cqtNames.Add(Main(cqtPipeline.Analyze(null, [], x, 2.25, grid120)));
        bpNames.Add(Main(bpPipeline.Analyze(Heard(2.25, midi, 0.25), [], [], 2.25, grid120)));
    }
    Console.WriteLine($"  C Am G F E → Cqt {string.Join(" ", cqtNames)}, BasicPitch {string.Join(" ", bpNames)}");
    Check(cqtNames.SequenceEqual(shapes.Select(sh => sh.Name)), "Cqt chroma: synthetic C, Am, G, F, E are recognised");
    Check(bpNames.SequenceEqual(shapes.Select(sh => sh.Name)), "BasicPitch chroma: C, Am, G, F, E are recognised");

    // 5. Am whose A has a strong 5th harmonic (C#) stays Am.
    var amStrong = new float[(int)(2.25 * sr)];
    AddChord(amStrong, 0.25, 2.25, 0.05, 45, 52, 57, 60, 64);
    for (int i = (int)(0.25 * sr); i < amStrong.Length; i++) amStrong[i] += (float)(0.05 * 0.8 * Math.Sin(2 * Math.PI * 220 * 5 * i / sr)); // C#6
    string amName = Main(cqtPipeline.Analyze(null, [], amStrong, 2.25, grid120));
    Console.WriteLine($"  Am with a strong 5th harmonic of A (C#) → {amName}");
    Check(amName == "Am", "an A with a strong 5th harmonic does not turn Am into A");

    // 6. Am for 4 beats with 50 ms of white noise on beats 2 and 3: all 4 beats Am.
    var amNoise = new float[(int)(2.25 * sr)];
    AddChord(amNoise, 0.25, 2.25, 0.05, 45, 52, 57, 60, 64);
    var rng = new Random(9);
    foreach (double at in new[] { 0.75, 1.25 })
        for (int i = 0; i < (int)(0.05 * sr); i++) amNoise[(int)(at * sr) + i] += (float)((rng.NextDouble() * 2 - 1) * 0.6);
    var noisyAm = new ChordDetection.Core.Beats.BeatChordPipeline(bo with { Chroma = ChordDetection.Core.Beats.ChromaSource.Cqt, UseKey = false },
        null, DetectionProfiles.StrokeQuality(DetectionSensitivity.Normal)).Analyze(null, [], amNoise, 2.25, grid120);
    var amBeats = noisyAm.BeatRows!.Where(r => r.Start >= 0.25 - 1e-9).Select(r => r.FinalChord).ToList();
    Console.WriteLine($"  Am + noise on beats 2 and 3 → {string.Join(" ", amBeats)}");
    Check(amBeats.Count == 4 && amBeats.All(n => n == "Am"), "noise bursts on beats 2 and 3 leave all 4 beats Am");

    // 7. Viterbi: one beat where G leads, between Cs, is smoothed to C.
    var scorer = new ChordDetection.Core.Beats.BeatChordScorer(bo);
    double[] P(string top, double pTop, string second, double pSecond)
    {
        var p = new double[scorer.States.Count];
        double rest = (1 - pTop - pSecond) / (p.Length - 2);
        for (int i = 0; i < p.Length; i++)
            p[i] = scorer.States[i].Name == top ? pTop : scorer.States[i].Name == second ? pSecond : rest;
        return p;
    }
    var seq = new List<double[]> { P("C", 0.8, "G", 0.1), P("C", 0.8, "G", 0.1), P("G", 0.45, "C", 0.35), P("C", 0.8, "G", 0.1), P("C", 0.8, "G", 0.1) };
    var smoothed = ChordDetection.Core.Beats.BeatChordViterbi.Decode(seq, scorer.States, bo).Select(i => scorer.States[i].Name).ToList();
    Console.WriteLine($"  C C (G 45% / C 35%) C C → {string.Join(" ", smoothed)}");
    Check(smoothed.All(n => n == "C"), "Viterbi smooths one beat where another chord leads");

    // 8. Silent beats are N.
    var silentThenC = new float[(int)(2.25 * sr)];
    AddChord(silentThenC, 1.25, 2.25, 0.05, 48, 52, 55, 60, 64);
    var sc = cqtPipeline.Analyze(null, [], silentThenC, 2.25, grid120);
    var scRows = sc.BeatRows!.Select(r => $"{r.FinalChord}{(r.IsSilent ? "(無音)" : "")}").ToList();
    Console.WriteLine($"  silence, silence, C, C → {string.Join(" ", scRows)}");
    Check(sc.BeatRows!.Where(r => r.End <= 1.25 + 1e-9).All(r => r.IsSilent && r.FinalChord == "N.C."), "silent beats are N (no chord)");

    // 9. Same result type as the note-based pipeline.
    Check(sc.Chords.All(c => c.Segment is not null) && sc.Beats is { Estimated: false } && sc.Chords.Any(c => c.Chord.Name == "C" && c.Chord.Confidence > 0 && c.Chord.Candidates.Count > 0),
        "the beat-wise result is a ChordAnalysis of DetectedChord (segment, confidence, candidates) plus the beats");

    // 10. The note-based pipeline selected: exactly the former service.
    var activationsC = Heard(2.0, [48, 52, 55, 60, 64]);
    var former = DetectionProfiles.CreateService(new SilentModel(), DetectionSensitivity.Normal).AnalyzeActivations(activationsC, 2.0);
    var notesRoute = DetectionProfiles.CreateService(new SilentModel(), DetectionSensitivity.Normal, null, DetectionPipeline.Notes).AnalyzeActivations(activationsC, 2.0);
    string Line2(ChordAnalysis a) => string.Join(" ", a.Chords.Select(c => $"{c.StartSeconds:0.00}-{c.EndSeconds:0.00}:{c.Chord.Name}"));
    Check(Line2(former) == Line2(notesRoute) && notesRoute.Beats is null, "判定方式 ストロークごと = the former pipeline (no beats)");
    var beatRoute = DetectionProfiles.CreateService(new SilentModel(), DetectionSensitivity.Normal, null, DetectionPipeline.Beats).AnalyzeActivations(activationsC, 2.0);
    Check(beatRoute.Beats is not null && beatRoute.Chords.Any(c => c.Chord.Name == "C"), "判定方式 拍ごと goes through the beat-wise pipeline");

    // 11. Beat tracking: a click every 0.5 s → 120 BPM, beats on the clicks.
    var clicks = new float[8 * sr];
    var crng = new Random(4);
    for (double t = 0.3; t < 8; t += 0.5)
        for (int i = 0; i < (int)(0.005 * sr); i++) clicks[(int)(t * sr) + i] = (float)((crng.NextDouble() * 2 - 1) * 0.8);
    var tracked = ChordDetection.Core.Beats.BeatTracker.Track(ChordDetection.Core.Beats.OnsetEnvelope.FromAudio(clicks), 8, bo);
    double worst = tracked.Beats.Max(b => Math.Abs(((b - 0.3) % 0.5 + 0.5) % 0.5 is var r && r > 0.25 ? r - 0.5 : r));
    Console.WriteLine($"  clicks every 0.5 s → {tracked.Bpm:0.0} BPM, {tracked.Beats.Count} beats, worst offset {worst * 1000:0} ms");
    Check(Math.Abs(tracked.Bpm - 120) <= 2 && worst <= 0.02 && tracked.Beats.Count >= 14, "beat tracking: 120 BPM clicks give 120 ± 2 BPM, beats within 20 ms");
}

// ---------- posterior (確率値) pipeline on synthetic model output, no Basic Pitch ----------
{
    const int bins = ChordDetection.Core.BasicPitchConstants.NoteBins;
    var po = new ChordDetection.Core.Beats.BeatChordOptions();
    var pipe = new ChordDetection.Core.Beats.BeatChordPipeline(po);
    var beatGrid = new BarGrid(120, 4, 0); // a beat every 0.5 s
    int FrameAt(double s) { int f = 0; while (ChordDetection.Core.BasicPitchConstants.FrameToSeconds(f) < s) f++; return f; }

    // Model output builder: note / onset probabilities per (time span, MIDI pitch).
    (float[] Note, float[] Onset) Empty(double seconds) { int n = FrameAt(seconds); return (new float[n * bins], new float[n * bins]); }
    void Put(float[] m, double from, double to, double v, params int[] midi)
    {
        int n = m.Length / bins;
        for (int f = FrameAt(from); f < Math.Min(n, FrameAt(to)); f++) foreach (int p in midi) m[f * bins + p - 21] = (float)v;
    }
    List<string> BeatsOf(NoteActivations a, double seconds) =>
        pipe.Analyze(a, [], [], seconds, beatGrid).BeatRows!.Select(r => r.FinalChord).ToList();
    int[] cMajor = [48, 52, 55, 60, 64], aMinor = [45, 52, 57, 60, 64], gMajor = [43, 47, 50, 55, 59, 67];

    // 1. C, E, G strong → C.
    var c1 = Empty(2);
    Put(c1.Note, 0, 2, 0.8, cMajor);
    var r1 = BeatsOf(new(c1.Note, c1.Onset), 2);
    Console.WriteLine($"  C E G → {string.Join(" ", r1)}");
    Check(r1.All(n => n == "C"), "posterior: C, E, G strong → C");

    // 2. A C E with a faint C# (5th harmonic of A) → stays Am.
    var a2 = Empty(2);
    Put(a2.Note, 0, 2, 0.8, aMinor);
    Put(a2.Note, 0, 2, 0.3, 73);
    var r2 = BeatsOf(new(a2.Note, a2.Onset), 2);
    Console.WriteLine($"  A C E + faint C# → {string.Join(" ", r2)}");
    Check(r2.All(n => n == "Am"), "posterior: a faint C# (5th harmonic of A) leaves Am");

    // 3. Noise below the floor on every other pitch changes nothing.
    var n3 = (Note: (float[])c1.Note.Clone(), Onset: (float[])c1.Onset.Clone());
    var noiseRng = new Random(3);
    for (int i = 0; i < n3.Note.Length; i++) if (n3.Note[i] == 0) n3.Note[i] = (float)(noiseRng.NextDouble() * (po.Floor - 0.001));
    var clean3 = pipe.Analyze(new(c1.Note, c1.Onset), [], [], 2, beatGrid).BeatRows!;
    var noisy3 = pipe.Analyze(new(n3.Note, n3.Onset), [], [], 2, beatGrid).BeatRows!;
    double diff3 = clean3.Zip(noisy3).Max(p => p.First.Chroma.Zip(p.Second.Chroma).Max(q => Math.Abs(q.First - q.Second)));
    Check(diff3 < 1e-12 && clean3.Select(r => r.FinalChord).SequenceEqual(noisy3.Select(r => r.FinalChord)),
        "posterior: noise below the floor changes neither the chroma nor the chords");

    // 4. Another chord only in the attack frames (high onset probability) → no effect.
    var a4 = (Note: (float[])c1.Note.Clone(), Onset: (float[])c1.Onset.Clone());
    for (double t = 0; t < 2; t += 0.5)
    {
        Put(a4.Note, t, t + 0.06, 0.95, 54, 58, 61, 66); // F#, A#, C#: F# major
        Put(a4.Onset, t, t + 0.06, 1.0, 54, 58, 61, 66);
    }
    var r4 = pipe.Analyze(new(a4.Note, a4.Onset), [], [], 2, beatGrid).BeatRows!;
    double diff4 = clean3.Zip(r4).Max(p => p.First.Chroma.Zip(p.Second.Chroma).Max(q => Math.Abs(q.First - q.Second)));
    Console.WriteLine($"  C with F# major in the attack frames → {string.Join(" ", r4.Select(r => r.FinalChord))} (chroma change {diff4:0.000})");
    Check(r4.All(r => r.FinalChord == "C") && diff4 < 1e-9, "posterior: a different chord in the attack frames has no effect");

    // 5. Overtones up high (B4, D5, G#5, Bb5, B5 of C, E, G) do not make another chord.
    var h5 = (Note: (float[])c1.Note.Clone(), Onset: (float[])c1.Onset.Clone());
    Put(h5.Note, 0, 2, 0.45, 71, 74, 80, 82, 83);
    var r5 = BeatsOf(new(h5.Note, h5.Onset), 2);
    Console.WriteLine($"  C + overtones B4 D5 G#5 Bb5 B5 → {string.Join(" ", r5)}");
    Check(r5.All(n => n == "C"), "posterior: high overtones do not turn C into another chord");

    // 6. One frame of another chord inside a beat → ignored by the median.
    var f6 = (Note: (float[])c1.Note.Clone(), Onset: (float[])c1.Onset.Clone());
    int odd = FrameAt(0.7);
    foreach (int p in cMajor) f6.Note[odd * bins + p - 21] = 0;
    foreach (int p in new[] { 54, 57, 61, 66 }) f6.Note[odd * bins + p - 21] = 0.95f; // F#m
    var r6 = pipe.Analyze(new(f6.Note, f6.Onset), [], [], 2, beatGrid).BeatRows!;
    double diff6 = r6[1].Chroma.Zip(clean3[1].Chroma).Max(q => Math.Abs(q.First - q.Second));
    Check(r6.All(r => r.FinalChord == "C") && diff6 < 1e-9, "posterior: one frame of another chord inside a beat is ignored (median)");

    // 7. C with E in the bass (C/E) → C.
    var b7 = Empty(2);
    Put(b7.Note, 0, 2, 0.8, 40, 48, 52, 55, 60, 64);
    var r7rows = pipe.Analyze(new(b7.Note, b7.Onset), [], [], 2, beatGrid).BeatRows!;
    Console.WriteLine($"  C/E (E2 C3 E3 G3 C4 E4) → {string.Join(" ", r7rows.Select(r => r.FinalChord))}, bass {r7rows[0].BassTop}");
    Check(r7rows.All(r => r.FinalChord == "C") && r7rows[0].BassTop == "E", "posterior: C over an E bass (C/E) is C");

    // 8. Silent beats → N.
    var s8 = Empty(2);
    Put(s8.Note, 1, 2, 0.8, cMajor);
    var r8 = pipe.Analyze(new(s8.Note, s8.Onset), [], [], 2, beatGrid).BeatRows!;
    Console.WriteLine($"  silence silence C C → {string.Join(" ", r8.Select(r => r.FinalChord + (r.IsSilent ? "(無音)" : "")))}");
    Check(r8[0].FinalChord == "N.C." && r8[1].FinalChord == "N.C." && r8[0].IsSilent && r8[2].FinalChord == "C", "posterior: silent beats are N");

    // 9. One beat of G between Cs → the HMM keeps C.
    var g9 = Empty(2.5);
    Put(g9.Note, 0, 1, 0.8, cMajor);
    Put(g9.Note, 1, 1.5, 0.8, gMajor);
    Put(g9.Note, 1.5, 2.5, 0.8, cMajor);
    var r9 = pipe.Analyze(new(g9.Note, g9.Onset), [], [], 2.5, beatGrid).BeatRows!;
    Console.WriteLine($"  C C G C C → top {string.Join(" ", r9.Select(r => r.Top1))}, HMM {string.Join(" ", r9.Select(r => r.FinalChord))}");
    Check(r9[2].Top1 == "G" && r9.All(r => r.FinalChord == "C"), "posterior: a one-beat flicker disappears in the HMM");

    // 10. Brush-stroke beats → the previous chord goes on.
    var sc10 = new ChordDetection.Core.Beats.BeatChordScorer(po);
    double[] Uniformish(params (int Pc, double V)[] v) { var c = new double[12]; foreach (var (pc, x) in v) c[pc] = x; double s = c.Sum(); return [.. c.Select(x => x / s)]; }
    var cFeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Uniformish((0, 1), (4, 1), (7, 1)), Uniformish((0, 1)), false, false);
    var gFeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Uniformish((7, 1), (11, 1), (2, 1)), Uniformish((7, 1)), false, false);
    var brush = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Uniformish((1, 1), (6, 1), (10, 1)), new double[12], false, true);
    var probs10 = new[] { cFeat, cFeat, brush, brush, gFeat, gFeat }.Select(sc10.Probabilities).ToList();
    var path10 = ChordDetection.Core.Beats.BeatChordViterbi.Decode(probs10, sc10.States, po).Select(i => sc10.States[i].Name).ToList();
    Console.WriteLine($"  C C brush brush G G → {string.Join(" ", path10)}");
    Check(probs10[2].Distinct().Count() == 1 && path10.SequenceEqual(["C", "C", "C", "C", "G", "G"]),
        "posterior: brush-stroke beats get equal probabilities and the previous chord goes on");

    // 11. JAMS labels → major / minor (or not scored).
    string?[] got11 = [.. new[] { "A:min7/1", "F:maj7/5", "G:7", "N", "Bb:maj", "C#:min", "E", "D:hdim7", "B:dim", "C:aug", "G:sus4", "A:5", "X" }
        .Select(ChordDetection.Core.Evaluation.MajMinLabels.FromHarte)];
    Console.WriteLine($"  JAMS → {string.Join(" ", got11.Select(g => g ?? "(対象外)"))}");
    Check(got11.SequenceEqual(new string?[] { "Am", "F", "G", "N", "Bb", "C#m", "E", null, null, null, null, null, null }),
        "JAMS labels: A:min7/1 → Am, F:maj7/5 → F, G:7 → G, N → N; dim / aug / sus / hdim7 not scored");
    const string jams = """
        {"annotations": [
          {"namespace": "chord", "annotation_metadata": {"data_source": "Lead sheet"},
           "data": [{"time": 0.0, "duration": 2.0, "value": "C:maj", "confidence": 1}]},
          {"namespace": "chord", "annotation_metadata": {"data_source": "Semi-automatic, from the performance"},
           "data": [{"time": 0.0, "duration": 1.0, "value": "A:min7/1", "confidence": 1},
                    {"time": 1.0, "duration": 1.0, "value": "B:dim", "confidence": 1}]},
          {"namespace": "tempo", "data": [{"time": 0.0, "duration": 2.0, "value": 96.0, "confidence": 1}]},
          {"namespace": "beat_position", "data": [
            {"time": 0.1, "duration": 0, "value": {"position": 4, "measure": 0, "num_beats": 4, "beat_units": 4}},
            {"time": 0.725, "duration": 0, "value": {"position": 1, "measure": 1, "num_beats": 4, "beat_units": 4}}]}
        ]}
        """;
    var track = ChordDetection.Core.Evaluation.GuitarSetJams.Parse("00_BN1-129-Eb_comp", jams);
    Check(track.Chords.Count == 2 && track.Chords[0].Label == "Am" && track.Chords[1].Label is null && track.Bpm == 96
          && track.Beats.Count == 2 && track.DownbeatIndex == 1 && track.ChordSource.StartsWith("Semi-automatic"),
        "JAMS: the Semi-automatic chord annotation is the reference; tempo and beat positions are read");
    Check(ChordDetection.Core.Evaluation.GuitarSetJams.IsComp("00_BN1-129-Eb_comp.jams") && !ChordDetection.Core.Evaluation.GuitarSetJams.IsComp("00_BN1-129-Eb_solo.jams"),
        "GuitarSet: only _comp takes are used");

    // 12. Accuracy by overlap time, against a hand-computed example.
    var reference12 = new List<ChordDetection.Core.Evaluation.MajMinSpan>
    {
        new(0, 2, "C", "C:maj"), new(2, 4, "Am", "A:min"), new(4, 5, null, "C:dim"), new(5, 6, "N", "N"),
    };
    var estimate12 = new List<(double, double, string)> { (0, 1.5, "C"), (1.5, 3, "A"), (3, 4, "Am"), (4, 6, "N") };
    var m12 = ChordDetection.Core.Evaluation.MajMinEvaluator.Measure(reference12, estimate12, 6);
    // Scored 5 s (4–5 not scored): correct C 1.5 + Am 1 + N 1 = 3.5 s → 70 %; A for Am 1 s (major ↔ minor); A for C 0.5 s (root).
    Console.WriteLine($"  accuracy {m12.Accuracy:P1} (scored {m12.ScoredSeconds} s), major↔minor {m12.QualitySeconds} s, root {m12.RootSeconds} s, changes {m12.Changes}");
    Check(Math.Abs(m12.ScoredSeconds - 5) < 1e-9 && Math.Abs(m12.Accuracy - 0.7) < 1e-9 && Math.Abs(m12.QualitySeconds - 1) < 1e-9
          && Math.Abs(m12.RootSeconds - 0.5) < 1e-9 && m12.Changes == 3 && Math.Abs(m12.ChangesPerMinute - 30) < 1e-9,
        "major / minor accuracy matches the hand-computed example (70 %, 1 s quality, 0.5 s root, 3 changes = 30 / min)");

    // 13. Frame → seconds equals basic_pitch's note_creation.model_frames_to_time (values computed with its formula in Python).
    var expected13 = new (int Frame, double Seconds)[] { (0, 0.0), (171, 1.9853061224489796), (172, 1.986590022675737), (500, 5.784336507936508), (1000, 11.558346938775511) };
    Check(expected13.All(e => Math.Abs(ChordDetection.Core.BasicPitchConstants.FrameToSeconds(e.Frame) - e.Seconds) < 1e-12),
        "frame → seconds equals basic_pitch model_frames_to_time (frames 0, 171, 172, 500, 1000)");
    Check(ChordDetection.Core.BasicPitchConstants.FramesPerSecond == 86, "basic_pitch ANNOTATIONS_FPS = 22050 // 256 = 86");
}

// ---------- note filters F1–F5 (取りすぎ対策) and the overuse metrics ----------
{
    const int nb = ChordDetection.Core.BasicPitchConstants.NoteBins;
    int B(int midi) => midi - 21;
    double[] Matrix(int frames) => new double[frames * nb];
    double V(double[] m, int t, int midi) => m[t * nb + B(midi)];
    var fo = new ChordDetection.Core.Beats.NoteFilterOptions();

    // 1. F1: a 40 ms blip disappears, a 300 ms note stays.
    var m1 = Matrix(86);
    for (int t = 10; t < 13; t++) m1[t * nb + B(60)] = 0.8;   // 3 frames ≈ 35 ms
    for (int t = 30; t < 56; t++) m1[t * nb + B(64)] = 0.8;   // 26 frames ≈ 300 ms
    ChordDetection.Core.Beats.NoteFilters.MedianOverTime(m1, 86, fo.F1Frames);
    Check(Enumerable.Range(0, 86).All(t => V(m1, t, 60) == 0) && V(m1, 43, 64) == 0.8 && V(m1, 31, 64) == 0.8,
        "F1: a 40 ms note disappears, a 300 ms note stays");

    // 2. F4: strong A2 (45), weak A3 (57) and E4 (64): only 57 and 64 shrink.
    var m2 = Matrix(1);
    m2[B(45)] = 0.9; m2[B(57)] = 0.3; m2[B(64)] = 0.3;
    ChordDetection.Core.Beats.NoteFilters.SubtractOvertones(m2, 1, fo);
    Console.WriteLine($"  F4: A2 0.9, A3 0.3, E4 0.3 → A2 {V(m2, 0, 45):0.00}, A3 {V(m2, 0, 57):0.00}, E4 {V(m2, 0, 64):0.00}");
    Check(V(m2, 0, 45) == 0.9 && V(m2, 0, 57) < 0.3 && V(m2, 0, 64) < 0.3, "F4: overtones of a strong low note shrink, the low note does not");

    // 3. F4: a real octave as strong as the low note is not removed.
    var m3 = Matrix(1);
    m3[B(45)] = 0.8; m3[B(57)] = 0.8;
    ChordDetection.Core.Beats.NoteFilters.SubtractOvertones(m3, 1, fo);
    Check(V(m3, 0, 57) > 0.3, "F4: an octave as strong as the low note stays (only weakened)");

    // 4–5. F2: ten pitches at once → at most 6; below 0.3 × the maximum → 0.
    var m4 = Matrix(1);
    for (int k = 0; k < 10; k++) m4[B(48 + k * 2)] = 0.9 - k * 0.04;
    ChordDetection.Core.Beats.NoteFilters.LimitPolyphony(m4, 1, fo.F2MaxPoly, fo.F2Rel);
    Check(m4.Count(v => v > 0) <= 6, "F2: of 10 pitches at once at most 6 stay");
    var m5 = Matrix(1);
    m5[B(48)] = 1.0; m5[B(52)] = 0.5; m5[B(55)] = 0.25;
    ChordDetection.Core.Beats.NoteFilters.LimitPolyphony(m5, 1, fo.F2MaxPoly, fo.F2Rel);
    Check(V(m5, 0, 55) == 0 && V(m5, 0, 52) == 0.5 && V(m5, 0, 48) == 1.0, "F2: a pitch below 0.3 × the frame's maximum becomes 0");

    // 6. F3: an even frame weighs about 0, a single pitch about 1.
    var m6 = Matrix(2);
    for (int b = 0; b < nb; b++) m6[b] = 0.1;
    m6[nb + B(60)] = 0.7;
    var ent6 = ChordDetection.Core.Beats.NoteFilters.WeightByEntropy(m6, 2, fo.F3Gamma);
    Console.WriteLine($"  F3: entropy even {ent6[0]:0.000} (value → {m6[0]:0.0000}), one pitch {ent6[1]:0.000} (→ {V(m6, 1, 60):0.00})");
    Check(m6[0] < 1e-6 && Math.Abs(V(m6, 1, 60) - 0.7) < 1e-9, "F3: an even frame weighs ~0, a single-pitch frame ~1");

    // 7–8. F5: in a strummed beat only pitches without an onset weaken; a beat without a strum is unchanged.
    int f05 = 0; while (ChordDetection.Core.BasicPitchConstants.FrameToSeconds(f05) < 0.5) f05++;
    int frames7 = 2 * f05;
    var onsets7 = new float[frames7 * nb];
    onsets7[2 * nb + B(48)] = 0.9f; onsets7[2 * nb + B(52)] = 0.9f;          // beat 1: two struck pitches
    onsets7[(f05 + 2) * nb + B(48)] = 0.9f;                                   // beat 2: only one
    var act7 = new NoteActivations(new float[frames7 * nb], onsets7);
    var m7 = Matrix(frames7);
    for (int t = 0; t < frames7; t++) { m7[t * nb + B(48)] = 0.8; m7[t * nb + B(52)] = 0.8; m7[t * nb + B(60)] = 0.8; }
    var strum7 = ChordDetection.Core.Beats.NoteFilters.WeakenRinging(m7, frames7, act7, [(0, 0.5), (0.5, 2.0 * 0.5 + 0.01)], fo);
    Check(strum7[0] && V(m7, 5, 60) == 0.4 && V(m7, 5, 48) == 0.8 && V(m7, 5, 52) == 0.8,
        "F5: in a strummed beat only the pitch without an onset is weakened");
    Check(!strum7[1] && V(m7, f05 + 5, 60) == 0.8 && V(m7, f05 + 5, 52) == 0.8, "F5: a beat without a strum is unchanged");

    // 9. Played notes: barely overlapping notes are not counted.
    var played9 = ChordDetection.Core.Evaluation.NoteOveruse.PlayedNotes(
        [new(0.1, 0.4, 48, 1), new(0.40, 1.0, 52, 2), new(0.48, 0.9, 55, 3)], 0, 0.5);
    Check(played9.SetEquals([48]), "played notes: overlaps under max(50 ms, 25 % of the beat) do not count");

    // 10. Causes of extra notes, against a hand-made example.
    var n10 = new double[nb];
    n10[B(48)] = 1.0; n10[B(52)] = 0.8; n10[B(55)] = 0.8;   // C E G played
    n10[B(74)] = 0.4;                                       // D5 = G3 + 19 → overtone
    n10[B(57)] = 0.3;                                       // A3, played in the previous beat → ringing
    n10[B(70)] = 0.3;                                       // Bb4 → other (F#4 would now be "a semitone off" from G)
    n10[B(40)] = 0.1;                                       // below 0.25 × max → not detected
    var chroma10 = ChordDetection.Core.Beats.FrameChroma.Fold(n10, new ChordDetection.Core.Beats.BeatChordOptions());
    var ov10 = ChordDetection.Core.Evaluation.NoteOveruse.Measure(n10, chroma10, [48, 52, 55], [48, 52, 57], false);
    string Causes(ChordDetection.Core.Evaluation.BeatOveruse o) => string.Join(" ", o.Extras.OrderBy(e => e.Midi).Select(e => $"{PitchClasses.MidiName(e.Midi)}:{e.Cause}"));
    Console.WriteLine($"  extra notes → {Causes(ov10)}; precision {ov10.TruePositives}/{ov10.TruePositives + ov10.FalsePositives}, extra energy {ov10.ExtraEnergy:0.00}");
    Check(Causes(ov10) == "A3:Ringing Bb4:Other D5:Overtone" && ov10.TruePositives == 3 && ov10.FalsePositives == 3 && ov10.FalseNegatives == 0,
        "extra notes: D5 overtone of G3, A3 ringing from the previous beat, Bb4 other");
    var brushed10 = ChordDetection.Core.Evaluation.NoteOveruse.Measure(n10, chroma10, [48, 52, 55], [48, 52, 57], true);
    Check(brushed10.Extras.All(e => e.Cause == ChordDetection.Core.Evaluation.ExtraCause.Brushing), "extra notes in a brush-stroke beat count as brushing first");

    // 11. Every filter off → exactly the current result.
    int frames11 = 3 * f05;
    var rng11 = new Random(11);
    var note11 = new float[frames11 * nb];
    var onset11 = new float[frames11 * nb];
    for (int i = 0; i < note11.Length; i++) { note11[i] = (float)Math.Pow(rng11.NextDouble(), 4); onset11[i] = (float)Math.Pow(rng11.NextDouble(), 8); }
    var act11 = new NoteActivations(note11, onset11);
    var bo11 = new ChordDetection.Core.Beats.BeatChordOptions();
    var direct = ChordDetection.Core.Beats.FrameChroma.FromActivations(act11, bo11);
    var viaMatrix = ChordDetection.Core.Beats.FrameChroma.FromNoteMatrix(ChordDetection.Core.Beats.FrameChroma.NoteMatrix(act11, bo11), bo11);
    Check(direct.Chroma.SequenceEqual(viaMatrix.Chroma) && direct.Bass.SequenceEqual(viaMatrix.Bass), "note matrix path without filters gives the same chroma bit for bit");
    var offTuned = bo11 with { Filters = new() { F1Frames = 13, F2Rel = 0.4, F3Gamma = 2, F4Scale = 1.5, F5Weight = 0.3 } };
    var rowsA = new ChordDetection.Core.Beats.BeatChordPipeline(bo11).Analyze(act11, [], [], frames11 / 86.0).BeatRows!;
    var rowsB = new ChordDetection.Core.Beats.BeatChordPipeline(offTuned).Analyze(act11, [], [], frames11 / 86.0).BeatRows!;
    Check(rowsA.Select(r => r.ToCsv()).SequenceEqual(rowsB.Select(r => r.ToCsv())), "all filters off → identical beat rows and chords");
    var on11 = new ChordDetection.Core.Beats.BeatChordPipeline(bo11 with { Filters = new ChordDetection.Core.Beats.NoteFilterOptions().AllOn() })
        .Analyze(act11, [], [], frames11 / 86.0).BeatRows!;
    Check(on11.Count == rowsA.Count && !on11.Select(r => r.ToCsv()).SequenceEqual(rowsA.Select(r => r.ToCsv())), "filters on change the chroma (the switch works)");
}

// ---------- root estimation D1–D3, cross-validation folds, root statistics ----------
{
    double[] Pcs(params (int Pc, double V)[] v) { var c = new double[12]; foreach (var (pc, x) in v) c[pc] += x; double s = c.Sum(); return s > 0 ? [.. c.Select(x => x / s)] : c; }
    var ro = new ChordDetection.Core.Beats.BeatChordOptions { HarmonicDecay = 0.1, BassRootBonus = 0.4, Temperature = 0.05 };
    string Top(ChordDetection.Core.Beats.BeatChordScorer sc, ChordDetection.Core.Beats.BeatFeature f)
    {
        var p = sc.ToOutput(sc.Probabilities(f));
        return sc.OutputStates[Array.IndexOf(p, p.Max())].Name;
    }

    // 1. D1: no bass energy → no bonus; a clear bass → the full bonus.
    var cTriad = Pcs((0, 1), (4, 1), (7, 1));
    var noBass = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, cTriad, Pcs((0, 1)), false, false) { LowEnergy = 0, TotalEnergy = 1 };
    var clearBass = noBass with { LowEnergy = 0.5 };
    var gateRatio = new ChordDetection.Core.Beats.BeatChordScorer(ro with { BassGate = ChordDetection.Core.Beats.BassGateMode.Ratio });
    var gateProp = new ChordDetection.Core.Beats.BeatChordScorer(ro with { BassGate = ChordDetection.Core.Beats.BassGateMode.Proportional });
    var noBonus = new ChordDetection.Core.Beats.BeatChordScorer(ro with { BassRootBonus = 0 });
    var full = new ChordDetection.Core.Beats.BeatChordScorer(ro);
    Check(gateRatio.Scores(noBass).SequenceEqual(noBonus.Scores(noBass)) && gateProp.Scores(noBass).SequenceEqual(noBonus.Scores(noBass)),
        "D1: no energy in MIDI 40–52 → the bass bonus is 0");
    Check(gateRatio.Scores(clearBass).SequenceEqual(full.Scores(clearBass)) && gateProp.Scores(clearBass).SequenceEqual(full.Scores(clearBass)),
        "D1: a clear bass (half the energy, one pitch class) → the bonus is unchanged");

    // 2. D2: C E G Bb → C; A C E G → Am (7th chords are judged, shown as major / minor).
    var seventh = new ChordDetection.Core.Beats.BeatChordScorer(ro with { SeventhChords = true });
    var c7 = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((0, 1), (4, 1), (7, 1), (10, 1)), new double[12], false, false);
    var am7 = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((9, 1), (0, 1), (4, 1), (7, 1)), new double[12], false, false);
    Console.WriteLine($"  D2: C E G Bb → {Top(seventh, c7)}, A C E G → {Top(seventh, am7)} (without D2: {Top(full, am7)}); states {seventh.States.Count}, outputs {seventh.OutputStates.Count}");
    Check(seventh.States.Count == 61 && seventh.OutputStates.Count == 25 && Top(seventh, c7) == "C" && Top(seventh, am7) == "Am",
        "D2: 61 states; C E G Bb → C, A C E G → Am");

    // 3. Cmaj7 with a strong C → C (not Em).
    var cM7Beat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((0, 2), (4, 1), (7, 1), (11, 1)), Pcs((0, 1)), false, false);
    Check(Top(seventh, cM7Beat) == "C" && Top(full, cM7Beat) == "C", "D2: C E G B with a strong C → C, not Em");

    // 4. D3: G# D F# B → E (a rootless E9).
    var rootless = new ChordDetection.Core.Beats.BeatChordScorer(ro with { RootlessNinths = true });
    var e9 = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((8, 1), (2, 1), (6, 1), (11, 1)), new double[12], false, false);
    Console.WriteLine($"  D3: G# D F# B → {Top(rootless, e9)} (without D3: {Top(full, e9)})");
    Check(Top(rootless, e9) == "E" && Top(full, e9) != "E", "D3: G# D F# B → E (rootless 9th); without D3 it is not E");

    // 2'. The pipeline end to end: C7 voicing over two modes, and a brush-stroke beat stays even per output class.
    const int bins = ChordDetection.Core.BasicPitchConstants.NoteBins;
    int FrameAt(double s) { int f = 0; while (ChordDetection.Core.BasicPitchConstants.FrameToSeconds(f) < s) f++; return f; }
    int n2 = FrameAt(2);
    var note2 = new float[n2 * bins];
    for (int f = 0; f < n2; f++) foreach (int p in new[] { 48, 52, 55, 58, 64 }) note2[f * bins + p - 21] = 0.8f;
    var act2 = new NoteActivations(note2, new float[n2 * bins]);
    foreach (var mode in new[] { ChordDetection.Core.Beats.ExtraStateMode.ViterbiThenMap, ChordDetection.Core.Beats.ExtraStateMode.SumThenViterbi })
    {
        var rows = new ChordDetection.Core.Beats.BeatChordPipeline(ro with { SeventhChords = true, RootlessNinths = true, ExtraStates = mode })
            .Analyze(act2, [], [], 2, new BarGrid(120, 4, 0));
        Check(rows.BeatRows!.All(r => r.FinalChord == "C") && rows.Chords.All(c => c.Chord.Name == "C"),
            $"D2 + D3 in the pipeline ({mode}): C7 voicing → C beats and chords");
    }
    var brushBeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, cTriad, new double[12], false, true);
    var both = new ChordDetection.Core.Beats.BeatChordScorer(ro with { SeventhChords = true, RootlessNinths = true });
    Check(both.ToOutput(both.Probabilities(brushBeat)).All(p => Math.Abs(p - 1.0 / 25) < 1e-12), "D2 + D3: a brush-stroke beat is even over the 25 output classes");

    // 5. D1–D3 off → bit for bit the current result, whatever their other values.
    var off = new ChordDetection.Core.Beats.BeatChordOptions();
    var offTuned = off with { BassMinRatio = 0.5, BassGateFrom = 45, BassGateTo = 60, RootlessWeight = 0.3, ExtraStates = ChordDetection.Core.Beats.ExtraStateMode.SumThenViterbi };
    var rng5 = new Random(5);
    int n5 = FrameAt(3);
    var note5 = new float[n5 * bins];
    var onset5 = new float[n5 * bins];
    for (int i = 0; i < note5.Length; i++) { note5[i] = (float)Math.Pow(rng5.NextDouble(), 4); onset5[i] = (float)Math.Pow(rng5.NextDouble(), 8); }
    var act5 = new NoteActivations(note5, onset5);
    var a5 = new ChordDetection.Core.Beats.BeatChordPipeline(off).Analyze(act5, [], [], 3);
    var b5 = new ChordDetection.Core.Beats.BeatChordPipeline(offTuned).Analyze(act5, [], [], 3);
    var sc5 = new ChordDetection.Core.Beats.BeatChordScorer(off);
    var manual = sc5.States.Select(st => st.IsNoChord ? off.NoChordScore
        : ChordDetection.Core.Beats.BeatChordScorer.Cosine(clearBass.Chroma, st.Template) + clearBass.Bass[st.Chord.Root] / clearBass.Bass.Sum() * off.BassRootBonus);
    Check(a5.BeatRows!.Select(r => r.ToCsv()).SequenceEqual(b5.BeatRows!.Select(r => r.ToCsv()))
          && a5.Chords.Select(c => (c.StartSeconds, c.Chord.Name, c.Chord.Score)).SequenceEqual(b5.Chords.Select(c => (c.StartSeconds, c.Chord.Name, c.Chord.Score)))
          && !sc5.HasExtraStates && sc5.States.Count == 25 && sc5.Scores(clearBass).SequenceEqual(manual),
        "D1–D3 off → identical beat rows, chords and scores (cosine + bass share × bonus)");

    // 6. Cross-validation: every player is measured exactly once and never tunes its own fold.
    var folds6 = ChordDetection.Core.Evaluation.CrossValidation.LeaveOnePlayerOut(["03", "00", "05", "01", "04", "02", "00"]);
    Check(folds6.Count == 6 && folds6.Select(f => f.Test).SequenceEqual(["00", "01", "02", "03", "04", "05"])
          && folds6.All(f => f.Tune.Count == 5 && !f.Tune.Contains(f.Test)),
        "cross-validation: 6 folds, each player measured once and absent from its own tuning set");
    Check(Math.Abs(ChordDetection.Core.Evaluation.CrossValidation.StandardDeviation([0.7, 0.8, 0.9]) - 0.1) < 1e-12, "standard deviation (n − 1) of 70 / 80 / 90 % is 10 pt");

    // 7. Root play rate and the new extra-note classes, against hand-made examples.
    Check(ChordDetection.Core.Evaluation.RootStats.IsRootPlayed("Am", new HashSet<int> { 45, 52 }) && !ChordDetection.Core.Evaluation.RootStats.IsRootPlayed("C", new HashSet<int> { 52, 55 })
          && !ChordDetection.Core.Evaluation.RootStats.IsRootPlayed("N", new HashSet<int> { 48 })
          && ChordDetection.Core.Evaluation.RootStats.IsRootLowestPlayed("C", new HashSet<int> { 48, 55, 64 }) && !ChordDetection.Core.Evaluation.RootStats.IsRootLowestPlayed("C", new HashSet<int> { 40, 48, 55 }),
        "root play rate: A2 counts for Am; E G does not for C; lowest played note E2 under C is not the root");
    Check(ChordDetection.Core.Evaluation.RootStats.Interval(7, 0) == 7 && ChordDetection.Core.Evaluation.RootStats.Interval(0, 7) == 5, "interval: G − C = 7, C − G = 5 (mod 12)");
    var n7 = new double[bins];
    n7[48 - 21] = 1.0; n7[52 - 21] = 0.8; n7[55 - 21] = 0.8; // C E G played
    n7[61 - 21] = 0.4;                                      // C#4: a semitone above C → ⑤
    n7[45 - 21] = 0.4;                                      // A2: an open string not played → ⑥
    n7[36 - 21] = 0.4;                                      // C2: an octave of the played C3 → ⑦ (per MIDI only)
    var ov7 = ChordDetection.Core.Evaluation.NoteOveruse.Measure(n7, ChordDetection.Core.Beats.FrameChroma.Fold(n7, off), [48, 52, 55], [], false);
    string Pc7 = string.Join(" ", ov7.Extras.OrderBy(e => e.Midi).Select(e => $"{PitchClasses.MidiName(e.Midi)}:{e.Cause}"));
    string Midi7 = string.Join(" ", ov7.MidiExtras.OrderBy(e => e.Midi).Select(e => $"{PitchClasses.MidiName(e.Midi)}:{e.Cause}"));
    Console.WriteLine($"  new classes: per pitch class {Pc7}; per MIDI {Midi7}");
    Check(Pc7 == "A2:OpenString C#4:Neighbor" && Midi7 == "C2:Octave A2:OpenString C#4:Other",
        "extra notes: C#4 a semitone off, A2 open string, C2 an octave of C3 (per MIDI only)");
}

// ---------- stay decided from the take, and triad + slash display ----------
{
    double[] Pcs(params (int Pc, double V)[] v) { var c = new double[12]; foreach (var (pc, x) in v) c[pc] += x; double s = c.Sum(); return [.. c.Select(x => x / s)]; }
    var so = new ChordDetection.Core.Beats.BeatChordOptions { HarmonicDecay = 0.1, BassRootBonus = 0.6, Temperature = 0.05, SelfTransition = 0.97 };
    var sc = new ChordDetection.Core.Beats.BeatChordScorer(so);
    var cBeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((0, 1), (4, 1), (7, 1)), new double[12], false, false);
    var gBeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((7, 1), (11, 1), (2, 1)), new double[12], false, false);
    var vague = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((0, 0.9), (4, 0.9), (7, 1), (11, 1), (2, 1)), new double[12], false, false);
    List<string> Path(IReadOnlyList<double[]> p, ChordDetection.Core.Beats.BeatChordOptions o, out double stay)
    {
        stay = ChordDetection.Core.Beats.BeatChordViterbi.StayFor(p, sc.States, o);
        return [.. ChordDetection.Core.Beats.BeatChordViterbi.Decode(p, sc.States, o with { SelfTransition = stay }).Select(i => sc.States[i].Name)];
    }
    var alternating = Enumerable.Range(0, 16).Select(i => sc.Probabilities(i % 2 == 0 ? cBeat : gBeat)).ToList();
    var oneVague = Enumerable.Range(0, 16).Select(i => sc.Probabilities(i == 8 ? vague : cBeat)).ToList();
    foreach (var mode in new[] { ChordDetection.Core.Beats.StayMode.FromChanges, ChordDetection.Core.Beats.StayMode.Estimated })
    {
        var o = so with { Stay = mode };
        var alt = Path(alternating, o, out double altStay);
        var fl = Path(oneVague, o, out double flStay);
        Console.WriteLine($"  stay {mode}: alternating C/G → {altStay:0.00} ({string.Join(" ", alt.Take(6))} …), C with one vague beat → {flStay:0.00}");
        Check(altStay <= 0.6 && alt.Select((n, i) => n == (i % 2 == 0 ? "C" : "G")).All(x => x),
            $"stay {mode}: a chord change on every beat → a low stay, C and G alternate");
        Check(flStay >= 0.85 && fl.All(n => n == "C"), $"stay {mode}: 16 beats of C with one vague beat → a high stay, the flicker disappears");
    }
    Check(ChordDetection.Core.Beats.BeatChordViterbi.StayFor(alternating, sc.States, so) == 0.97, "stay Fixed: SelfTransition as it is");

    // Fixed → bit for bit the current result whatever the other stay values.
    const int bins = ChordDetection.Core.BasicPitchConstants.NoteBins;
    int frames = 0; while (ChordDetection.Core.BasicPitchConstants.FrameToSeconds(frames) < 3) frames++;
    var rng = new Random(7);
    var note = new float[frames * bins];
    var onset = new float[frames * bins];
    for (int i = 0; i < note.Length; i++) { note[i] = (float)Math.Pow(rng.NextDouble(), 4); onset[i] = (float)Math.Pow(rng.NextDouble(), 8); }
    var act = new NoteActivations(note, onset);
    var baseO = new ChordDetection.Core.Beats.BeatChordOptions();
    var a = new ChordDetection.Core.Beats.BeatChordPipeline(baseO).Analyze(act, [], [], 3);
    var b = new ChordDetection.Core.Beats.BeatChordPipeline(baseO with { StayMin = 0.3, StayMax = 0.9, StayGain = 2, StayPriorBeats = 1 }).Analyze(act, [], [], 3);
    Check(a.BeatRows!.Select(r => r.ToCsv()).SequenceEqual(b.BeatRows!.Select(r => r.ToCsv())) && a.Chords.Select(c => c.Chord.Name).SequenceEqual(b.Chords.Select(c => c.Chord.Name))
          && a.BeatStay == baseO.SelfTransition, "stay Fixed → identical beat rows and chords; BeatStay = SelfTransition");

    // Triad + slash display.
    var cat = ChordCatalog.Default;
    var simp = new ChordSimplifier();
    DetectedChord D(int root, string type, int? bass, int? lowest) =>
        new(0, 1, new ChordResult(root, cat[type], bass, 0), new ChordDetection.Core.Segmentation.NoteSegment(0, 1, [], lowest));
    var samples = new[] { D(9, "7sus4", 4, 40), D(11, "m7", 11, 47), D(2, "5", 2, 50), D(2, "", 2, 45), D(0, "", 0, 48) };
    var triads = samples.Select(simp.TriadWithBass).Select(c => c.Name).ToList();
    Console.WriteLine($"  triad + slash: {string.Join(" ", samples.Select(s => s.Chord.Name))} → {string.Join(" ", triads)}");
    Check(triads.SequenceEqual(["A/E", "Bm", "D", "D/A", "C"]), "triad + slash: A7sus4/E → A/E, Bm7 → Bm, D5 → D, D over A → D/A, C over C → C");
    var timeline = samples.Select((s, i) => s with { StartSeconds = i, EndSeconds = i + 1 }).ToList();
    Check(simp.SimplifyTimeline(timeline, DisplayLevel.Basic).Select(c => c.Name)
            .SequenceEqual(timeline.Select(t => simp.Simplify(t.Chord, DisplayLevel.Basic).Name)),
        "SimplifyTimeline without triadWithBass is unchanged");
    Check(simp.SimplifyTimeline(timeline, DisplayLevel.Basic, triadWithBass: true).Select(c => c.Name).SequenceEqual(["A/E", "Bm", "D", "D/A", "C"]),
        "SimplifyTimeline with triadWithBass shows the triads with slash bass");

    // 6th in the bass as the relative minor (flag, off by default).
    var sixth = new[] { D(2, "", 2, 47), D(7, "", 7, 52), D(9, "", 9, 54), D(2, "", 2, 45), D(11, "m", 11, 55), D(2, "7", 2, 47) };
    var off = sixth.Select(simp.TriadWithBass).Select(c => c.Name).ToList();
    var on = sixth.Select(c => simp.TriadWithBass(c, sixthBassAsMinor: true)).Select(c => c.Name).ToList();
    Console.WriteLine($"  6th bass: {string.Join(" ", off)} → {string.Join(" ", on)}");
    Check(off.SequenceEqual(["D/B", "G/E", "A/F#", "D/A", "Bm/G", "D/B"]) && on.SequenceEqual(["Bm", "Em", "F#m", "D/A", "Bm/G", "Bm"]),
        "6th bass: D/B → Bm, G/E → Em, A/F# → F#m (D7 over B too); D/A and a minor chord unchanged; off → as before");
    Check(simp.SimplifyTimeline(timeline, DisplayLevel.Basic, triadWithBass: true, sixthBassAsMinor: true).Select(c => c.Name).SequenceEqual(["A/E", "Bm", "D", "D/A", "C"]),
        "6th bass on: chords without a 6th in the bass are shown as before");
}

// ---------- the app's beat-wise defaults are the evaluated ones ----------
{
    foreach (var sens in Enum.GetValues<ChordDetection.Core.DetectionSensitivity>())
    {
        var legacy = ChordDetection.Core.DetectionProfiles.BeatsLegacy(sens);
        var app = ChordDetection.Core.DetectionProfiles.Beats(sens);
        // ChordTypes and Filters are new objects on every call; compared by value below.
        var evaluated = ChordDetection.Core.Beats.ChangeSpeeds.Apply(legacy with { ChordTypes = app.ChordTypes, Filters = app.Filters, HarmonicDecay = 0.1, BassRootBonus = 0.6, Temperature = 0.05,
            UseKeyPrior = true, KeyPriorLambda = 0.03,
            Stay = ChordDetection.Core.Beats.StayMode.Fixed, SelfTransition = 0.97 }, ChordDetection.Core.Beats.ChangeSpeed.Normal);
        Check(app == evaluated && app.ChordTypes.SequenceEqual(legacy.ChordTypes) && app.Temperature == 0.05 && app.UseKeyPrior && app.KeyPriorLambda == 0.03
              && Math.Abs(ChordDetection.Core.Beats.ChangeSpeeds.KappaOf(app.Temperature, app.SelfTransition) - 0.333) < 1e-9
              && legacy.Temperature == 0.1 && legacy.SelfTransition == 0.85 && !legacy.UseKeyPrior,
            $"app defaults ({sens}): recommended values + key prior λ 0.03 + ふつう (κ 0.333); the old ones stay as BeatsLegacy");
    }
}

// ---------- reading labels: a header after comment lines ----------
Check(ChordDetection.Core.Evaluation.ChordAccuracyEvaluator.ParseLabels(["# bpm=120", "start_sec,end_sec,chord", "0,1,C", "1,2,N"]).Count == 2,
    "label files may start with comments before the header");

// ---------- diagnostics log (診断ログ) ----------
{
    // Played A2 D3 B3; B3 came out quiet (0.3 < MinAmplitude 0.4), E4 is A2's 3rd harmonic,
    // the model heard G4 weakly (0.3) and F#6 (out of range) without a note.
    var dNotes = new List<NoteEvent> { new(0, 1, 45, 0.8), new(0, 1, 50, 0.8), new(0, 1, 59, 0.3), new(0, 1, 64, 0.5) };
    var dSegment = new NoteSegment(0, 1, [N(45, 0.8), N(50, 0.8), N(64, 0.5)], 45);
    int frames = ChordDetection.Core.BasicPitchConstants.FramesPerSecond, bins = ChordDetection.Core.BasicPitchConstants.NoteBins;
    var frameAct = new float[frames * bins];
    var onsetAct = new float[frames * bins];
    frameAct[10 * bins + (67 - 21)] = 0.3f;
    frameAct[10 * bins + (90 - 21)] = 0.5f;
    var dAnalysis = new ChordDetection.Core.ChordAnalysis(dNotes, [new DetectedChord(0, 1, C, dSegment)], 1)
    {
        Activations = new NoteActivations(frameAct, onsetAct),
    };
    var log = ChordDetection.Core.Diagnostics.NoteDiagnostics.Explain(dAnalysis, DetectionSensitivity.Normal);
    foreach (var r in log) Console.WriteLine($"  {PitchClasses.MidiName(r.Pitch),-4} {ChordDetection.Core.Diagnostics.NoteDiagnostics.FateName(r.Fate)}: {r.Reason}");
    ChordDetection.Core.Diagnostics.NoteFate FateOf(int pitch) => log.Single(r => r.Pitch == pitch).Fate;
    Check(FateOf(45) == ChordDetection.Core.Diagnostics.NoteFate.Counted && FateOf(50) == ChordDetection.Core.Diagnostics.NoteFate.Counted, "log: A2 and D3 counted");
    Check(FateOf(64) == ChordDetection.Core.Diagnostics.NoteFate.Overtone && log.Single(r => r.Pitch == 64).Overtone.Contains("A2"), "log: E4 dropped as A2's overtone");
    Check(FateOf(59) == ChordDetection.Core.Diagnostics.NoteFate.BelowMinAmplitude, "log: the quiet B3 is dropped by the amplitude limit");
    Check(FateOf(67) == ChordDetection.Core.Diagnostics.NoteFate.NotDecoded && log.Single(r => r.Pitch == 67).FramePeak is > 0.29 and < 0.31, "log: G4 heard weakly by the model");
    Check(FateOf(90) == ChordDetection.Core.Diagnostics.NoteFate.OutOfRange, "log: F#6 above the frequency limit");
    var csv = ChordDetection.Core.Diagnostics.NoteDiagnostics.ToCsv(log);
    Check(csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == log.Count + 1 && csv.StartsWith("区間開始"), "log: CSV has a header and one line per row");
}

// ---- evaluation suite: spliced set, own recordings, metrics, pass rules, regression check ----
{
    const int sr = 8000;
    // Synthetic takes: two chords each, 0.5 s beats; the audio is a steady sine chord per span (its own phase per take).
    Su.SpliceSource Source(string name, string player, double tempo, string first, string second) =>
        new(name, player, tempo, 4, [.. Enumerable.Range(0, 17).Select(i => i * 0.5)],
        [
            new Su.RefSpan(0, 4, first, first, ChordDetection.Core.Evaluation.MajMinLabels.Root(first), false),
            new Su.RefSpan(4, 8, second, second, ChordDetection.Core.Evaluation.MajMinLabels.Root(second), false),
        ]);
    var sources = new List<Su.SpliceSource>
    {
        Source("00_a", "00", 120, "C", "G"), Source("00_b", "00", 122, "Am", "F"), Source("01_a", "01", 118, "D", "Bm"),
        Source("04_a", "04", 120, "E", "A"), Source("05_a", "05", 120, "Em", "C"),
    };
    var audioCache = new Dictionary<string, float[]>();
    float[] AudioOf(string name)
    {
        if (audioCache.TryGetValue(name, out var cached)) return cached;
        var src = sources.Single(s => s.Name == name);
        var a = new float[8 * sr];
        int seed = name.Sum(c => c);
        for (int i = 0; i < a.Length; i++)
        {
            double t = (double)i / sr;
            var span = src.Chords.First(c => t < c.End);
            int root = ChordDetection.Core.Evaluation.MajMinLabels.Root(span.MajMin!);
            bool minor = span.MajMin!.EndsWith('m');
            foreach (var (iv, k) in new[] { (0, 0), (minor ? 3 : 4, 1), (7, 2) })
                a[i] += (float)(0.2 * Math.Sin(2 * Math.PI * 220 * Math.Pow(2, (root + iv) / 12.0) * t + seed * 0.7 + k * 1.3 + (span.Start > 0 ? 2.1 : 0)));
        }
        return audioCache[name] = a;
    }
    var splice = new Su.SpliceSettings { Seed = 7, SongsPerSplit = 4, LengthSeconds = 6, TunePlayers = ["00", "01"], TestPlayers = ["04", "05"] };

    // 1. same seed → same songs, audio and labels
    var plan1 = Su.Splicer.Plan(sources, splice, "beat1", "tune", sr);
    var plan2 = Su.Splicer.Plan(sources, splice, "beat1", "tune", sr);
    bool samePlan = plan1.Count == plan2.Count && plan1.Zip(plan2).All(p => p.First.Pieces.SequenceEqual(p.Second.Pieces));
    bool sameAudio = plan1.Zip(plan2).All(p => Su.Splicer.WavBytes(Su.Splicer.Render(p.First, AudioOf, 10), sr)
        .SequenceEqual(Su.Splicer.WavBytes(Su.Splicer.Render(p.Second, AudioOf, 10), sr)));
    bool sameLabels = plan1.Zip(plan2).All(p => Su.SuiteLabels.Write(p.First.Labels()) == Su.SuiteLabels.Write(p.Second.Labels()) && p.First.BeatsCsv() == p.Second.BeatsCsv());
    var otherSeed = Su.Splicer.Plan(sources, splice with { Seed = 8 }, "beat1", "tune", sr);
    Check(plan1.Count == 4 && samePlan && sameAudio && sameLabels && !otherSeed.Zip(plan1).All(p => p.First.Pieces.SequenceEqual(p.Second.Pieces)),
        "suite 1: spliced set — the same seed gives the same audio and labels (another seed differs)");

    // 2. one chord per beat → reference changes = beats − 1 (labels written and read back)
    bool changesOk = plan1.All(song =>
    {
        var (spans, problems) = Su.SuiteLabels.Read(Su.SuiteLabels.Write(song.Labels()).Split('\n'));
        int changes = Su.SuiteMetrics.Boundaries(spans.Select(s => (s.Start, s.End, (string?)s.MajMin)).ToList()).Count;
        return problems.Count == 0 && changes == song.Pieces.Count - 1 && song.BeatTimes.Count == song.Pieces.Count + 1;
    });
    var plan2Beats = Su.Splicer.Plan(sources, splice, "beat2", "tune", sr);
    bool twoBeats = plan2Beats.All(s => s.Labels().All(l => Math.Abs(l.End - l.Start - 1.0) < 1e-6 || l.End == s.Duration));
    Check(changesOk && twoBeats, "suite 2: spliced set — 1-beat songs change on every beat (beats − 1), 2-beat songs every 2 beats");

    // 3. tuning songs never use players 04 / 05, and one song uses one player
    var tuneAll = splice.Patterns.SelectMany(p => Su.Splicer.Plan(sources, splice, p, "tune", sr)).ToList();
    var testAll = splice.Patterns.SelectMany(p => Su.Splicer.Plan(sources, splice, p, "test", sr)).ToList();
    Check(tuneAll.Count > 0 && tuneAll.All(s => s.Pieces.All(p => p.Player is "00" or "01" && p.Player == s.Player))
        && testAll.All(s => s.Pieces.All(p => p.Player is "04" or "05" && p.Player == s.Player)),
        "suite 3: spliced set — tuning songs use players 00–03 only, final ones 04–05, never mixed in a song");

    // 4. no click at the joins: the largest sample-to-sample step near a join stays within the steady signal's
    double MaxStep(float[] x, int from, int to) { double m = 0; for (int i = Math.Max(1, from); i < Math.Min(x.Length, to); i++) m = Math.Max(m, Math.Abs(x[i] - x[i - 1])); return m; }
    (double Join, double Body) Steps(Su.SplicedSong song, double crossfadeMs)
    {
        var x = Su.Splicer.Render(song, AudioOf, crossfadeMs);
        var joins = song.BeatTimes.Skip(1).SkipLast(1).Select(t => (int)Math.Round(t * sr)).ToList();
        int w = sr / 100;
        double join = joins.Max(j => MaxStep(x, j - w, j + w));
        double body = joins.Zip(joins.Skip(1)).Max(p => MaxStep(x, p.First + 2 * w, p.Second - 2 * w));
        return (join, body);
    }
    var song0 = plan1[0];
    var smooth = Steps(song0, 10);
    var hard = Steps(song0, 0.0001);
    Check(smooth.Join <= smooth.Body * 1.25 && hard.Join > smooth.Body * 1.5,
        $"suite 4: spliced set — no click at the joins with 10 ms crossfade (join step {smooth.Join:0.000} vs steady {smooth.Body:0.000}; a hard cut gives {hard.Join:0.000})");

    // 5. a ".wav" holding MP3 is read by its content
    string tmp = Path.Combine(Path.GetTempPath(), "suite_mp3_check");
    Directory.CreateDirectory(tmp);
    var tone = new float[44100 * 2];
    for (int i = 0; i < tone.Length; i++) tone[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 440 * i / 44100.0));
    string pcm = Path.Combine(tmp, "tone_pcm.wav");
    File.WriteAllBytes(pcm, Su.Splicer.WavBytes(tone, 44100));
    string mp3 = Path.Combine(tmp, "tone.mp3"), fake = Path.Combine(tmp, "tone_is_mp3.wav");
    bool encoded = false;
    try
    {
        using (var reader = new NAudio.Wave.WaveFileReader(pcm)) NAudio.Wave.MediaFoundationEncoder.EncodeToMp3(reader, mp3, 128000);
        File.Copy(mp3, fake, overwrite: true);
        encoded = true;
    }
    catch (Exception e) { Console.WriteLine($"  (MP3 encoder unavailable: {e.GetType().Name}; only the content check runs)"); }
    bool sniffOk = Su.AudioSniff.Detect("ID3\u0003\0\0\0\0\0\0"u8) == Su.AudioKind.Mp3 && Su.AudioSniff.Detect(new byte[] { 0xFF, 0xFB, 0x90, 0x64 }) == Su.AudioKind.Mp3
        && Su.AudioSniff.Detect(File.ReadAllBytes(pcm).AsSpan(0, 12)) == Su.AudioKind.Wav;
    bool readOk = true;
    if (encoded)
    {
        var a = Su.SuiteAudio.Load(fake);
        double seconds = (double)a.FrameCount / a.SampleRate;
        double rms = Math.Sqrt(a.Samples.Average(v => (double)v * v));
        readOk = Su.AudioSniff.Detect(fake) == Su.AudioKind.Mp3 && Math.Abs(seconds - 2) < 0.2 && rms > 0.1;
        Console.WriteLine($"  MP3 in .wav: {seconds:0.000} s, rms {rms:0.000}");
    }
    Check(sniffOk && readOk, $"suite 5: a .wav holding MP3 is detected by content{(encoded ? " and read" : "")}");

    // 6. X spans are left out of every metric
    var withX = new List<Su.RefSpan> { new(0, 2, "C", "C", 0, false), new(2, 4, "X", null, null, true), new(4, 6, "G", "G", 7, false) };
    var noX = new List<Su.RefSpan> { new(0, 2, "C", "C", 0, false), new(2, 4, "C", "C", 0, false), new(4, 6, "G", "G", 7, false) };
    var flickery = new List<Su.PredSpan> { new(0, 2, "C", 0), new(2, 2.5, "Am", 9), new(2.5, 3, "C", 0), new(3, 4, "F", 5), new(4, 6, "G", 7) };
    var steady = new List<Su.PredSpan> { new(0, 4, "C", 0), new(4, 6, "G", 7) };
    double[] beatsHalf = [.. Enumerable.Range(0, 13).Select(i => i * 0.5)];
    var sx1 = Su.SuiteMetrics.Measure(withX, flickery, beatsHalf, 6);
    var sx2 = Su.SuiteMetrics.Measure(withX, steady, beatsHalf, 6);
    var sx3 = Su.SuiteMetrics.Measure(noX, flickery, beatsHalf, 6);
    Check(sx1 == sx2 && sx1.EvaluatedSeconds == 4 && sx1.Accuracy == 1 && sx1.BassAccuracy == 1 && sx1.PredChanges == 0 && sx1.RefChanges == 0 && sx1.Flickers == 0
        && sx3.Flickers == 1 && sx3.PredChanges == 4 && sx3.Accuracy < 1,
        "suite 6: X spans are left out of accuracy, bass, changes, change points and flickers");

    // 7. label file check: gap, overlap, unreadable name, short coverage
    var bad = Su.SuiteLabels.Validate(["start_sec,end_sec,chord", "0,1,C", "1.5,2,G", "1.8,3,Am", "3,4,Hm7q"], 5);
    var good = Su.SuiteLabels.Validate(["0,1.5,C", "1.5,3,X", "3,4.99,D/F#", "4.99,5,N"], 5);
    Check(bad.Any(p => p.StartsWith("隙間: 1.000〜1.500")) && bad.Any(p => p.StartsWith("重なり")) && bad.Any(p => p.Contains("'Hm7q' を読めません"))
        && bad.Any(p => p.Contains("最後の区間の後")) && good.Count == 0,
        $"suite 7: label check finds the gap, the overlap, the unreadable name and the uncovered end ({bad.Count} problems; a clean file has none)");

    // 8. change-point F and change ratio on a hand-made example
    var refF = new List<Su.RefSpan> { new(0, 2, "C", "C", 0, false), new(2, 4, "G", "G", 7, false), new(4, 6, "Am", "Am", 9, false), new(6, 8, "F", "F", 5, false) };
    var estF = new List<Su.PredSpan> { new(0, 2.1, "C", 0), new(2.1, 3, "G", 7), new(3, 4.3, "Em", 4), new(4.3, 6, "Am", 9), new(6, 8, "F", 5) };
    var sf = Su.SuiteMetrics.Measure(refF, estF, [.. Enumerable.Range(0, 17).Select(i => i * 0.5)], 8);
    int oneToOne = Su.SuiteMetrics.Match([2.0], [1.95, 2.05], _ => 0.15);
    Check(sf.PredChanges == 4 && sf.RefChanges == 3 && sf.BoundaryHits == 2 && Math.Abs(sf.BoundaryF - 4.0 / 7) < 1e-9
        && Math.Abs(sf.ChangeRatio - 4.0 / 3) < 1e-9 && Math.Abs(sf.Precision - 0.5) < 1e-9 && oneToOne == 1
        && Math.Abs(Su.SuiteMetrics.Tolerance(1, [0, 0.2, 0.4, 0.6, 0.8, 1.0, 1.2], new Su.MetricOptions()) - 0.1) < 1e-9,
        $"suite 8: change-point F = 4/7 ({sf.BoundaryF:0.000}) and change ratio = 4/3 ({sf.ChangeRatio:0.000}); one estimate matches one reference; tolerance = min(½ beat, 150 ms)");

    // 9. with bass: C/E estimated as C is wrong, as C/E right
    Check(Su.SuiteLabels.TryParseName("C/E", 0, 2, new ChordNameParser(), out var cOverE) && cOverE.MajMin == "C" && cOverE.Bass == 4
        && Su.SuiteMetrics.Measure([cOverE], [new(0, 2, "C", 0)], null, 2).BassAccuracy == 0
        && Su.SuiteMetrics.Measure([cOverE], [new(0, 2, "C", 4)], null, 2).BassAccuracy == 1
        && Su.SuiteMetrics.Measure([cOverE], [new(0, 2, "C", 0)], null, 2).Accuracy == 1
        && Su.SuiteLabels.HarteBass("A:min7/b3") == 0 && Su.SuiteLabels.HarteBass("F:maj7/5") == 0 && Su.SuiteLabels.HarteBass("G:7") == 7,
        "suite 9: with-bass accuracy — C/E as C is wrong, as C/E right (major / minor accuracy right both times); Harte bass degrees read");

    // 10. pass rules: pass, fail and reference only
    var th = new Su.Thresholds();
    var pass = Su.Verdict.SplicedTarget([0.02, 0.015, 0.025, 0.018, 0.022, 0.012], th);
    var failSmall = Su.Verdict.SplicedTarget([0.005, 0.004, 0.006, 0.005], th);
    var ownFew = Su.Verdict.OwnTarget([0.05, 0.01], th);
    var ownPass = Su.Verdict.OwnTarget([0.01, 0.0, 0.02, -0.001], th);
    var ownFail = Su.Verdict.OwnTarget([0.01, -0.06, 0.02, 0.03], th);
    var gsFail = Su.Verdict.GuitarSetGuard(-0.004, new Dictionary<string, double> { ["Funk"] = -0.012, ["Rock"] = 0.001 }, th);
    var gsPass = Su.Verdict.GuitarSetGuard(-0.004, new Dictionary<string, double> { ["Funk"] = -0.008, ["Rock"] = 0.001 }, th);
    var guardOther = Su.Verdict.OtherGuard([-0.004, -0.003], th);
    var guardOtherFail = Su.Verdict.OtherGuard([-0.006, -0.005], th);
    var all1 = Su.Verdict.Overall([("a", pass), ("own", ownFew)], [("gs", gsPass)]);
    var all2 = Su.Verdict.Overall([("own", ownFew)], [("gs", gsPass)]);
    var all3 = Su.Verdict.Overall([("a", pass)], [("gs", gsFail)]);
    Check(pass.Outcome == Su.Outcome.Pass && failSmall.Outcome == Su.Outcome.Fail && ownFew.Outcome == Su.Outcome.Reference
        && ownPass.Outcome == Su.Outcome.Pass && ownFail.Outcome == Su.Outcome.Fail && gsFail.Outcome == Su.Outcome.Fail && gsPass.Outcome == Su.Outcome.Pass
        && guardOther.Outcome == Su.Outcome.Pass && guardOtherFail.Outcome == Su.Outcome.Fail && all1.Outcome == Su.Outcome.Pass && all2.Outcome == Su.Outcome.Reference && all3.Outcome == Su.Outcome.Fail,
        $"suite 10: pass rules — pass / fail / reference only judged right (e.g. {failSmall.Reason}; {ownFew.Reason}; {gsFail.Reason})");

    // 11. bootstrap: the same seed gives the same interval
    double[] sample = [0.01, -0.02, 0.03, 0.05, 0.0, 0.015, -0.005, 0.02];
    var ci1 = Su.Verdict.BootstrapMeanInterval(sample, 1000, 42);
    var ci2 = Su.Verdict.BootstrapMeanInterval(sample, 1000, 42);
    var ci3 = Su.Verdict.BootstrapMeanInterval(sample, 1000, 43);
    Check(ci1 == ci2 && ci1 != ci3 && ci1.Low < sample.Average() && sample.Average() < ci1.High,
        $"suite 11: bootstrap — the same seed gives the same interval [{ci1.Low:0.0000}, {ci1.High:0.0000}]");

    // 12. regression check: differences listed only when the output changed
    string g1 = Su.Golden.Format([(0, 2, "Bm7"), (2, 4, "A"), (4, 6, "G")]);
    string g2 = Su.Golden.Format([(0, 2, "Bm7"), (2, 3, "A"), (3, 4, "D/A"), (4, 6, "G")]);
    var same = Su.Golden.Compare(g1, g1);
    var changed = Su.Golden.Compare(g1, g2);
    Check(same.Count == 0 && changed.Count == 1 && changed[0] == new Su.GoldenDiff(3, 4, "A", "D/A"),
        $"suite 12: regression check — nothing listed when unchanged, the changed stretch when changed ({changed.FirstOrDefault()})");
}

// ---------- structured rework, main line: B(i) keeps 25 Viterbi states, bass bonus on the chord tones ----------
{
    double[] Pcs(params (int Pc, double V)[] v) { var c = new double[12]; foreach (var (pc, x) in v) c[pc] += x; double s = c.Sum(); return s > 0 ? [.. c.Select(x => x / s)] : c; }
    var so = new ChordDetection.Core.Beats.BeatChordOptions { HarmonicDecay = 0.1, BassRootBonus = 0.6, Temperature = 0.05, SelfTransition = 0.97 };

    // 1. B(i): 7th chords summed into the output classes before the Viterbi → 25 states, the same κ as without them.
    var bOpt = so with { SeventhChords = true, ExtraStates = ChordDetection.Core.Beats.ExtraStateMode.SumThenViterbi };
    var bSc = new ChordDetection.Core.Beats.BeatChordScorer(bOpt);
    var baseSc = new ChordDetection.Core.Beats.BeatChordScorer(so);
    int nB = ChordDetection.Core.Beats.BeatChordPipeline.ViterbiStatesOf(bSc, bOpt).Count;
    int nBase = ChordDetection.Core.Beats.BeatChordPipeline.ViterbiStatesOf(baseSc, so).Count;
    int nMap = ChordDetection.Core.Beats.BeatChordPipeline.ViterbiStatesOf(bSc, bOpt with { ExtraStates = ChordDetection.Core.Beats.ExtraStateMode.ViterbiThenMap }).Count;
    double Kappa(int n) => so.Temperature * Math.Log((n - 1) * so.SelfTransition / (1 - so.SelfTransition));
    Check(nB == 25 && nBase == 25 && nMap > 25 && Math.Abs(Kappa(nB) - Kappa(nBase)) < 1e-12,
        $"B(i): the Viterbi runs on {nB} states (baseline {nBase}, mapped after: {nMap}), κ {Kappa(nB):0.###} unchanged");

    // 2. Bass bonus mode RootShare (default) gives exactly the old scores.
    var beat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((9, 1), (1, 1), (4, 1)), Pcs((4, 1)), false, false);
    var explicitRoot = new ChordDetection.Core.Beats.BeatChordScorer(so with { BassBonus = ChordDetection.Core.Beats.BassBonusMode.RootShare });
    Check(explicitRoot.Scores(beat).SequenceEqual(baseSc.Scores(beat)), "bass bonus RootShare (default) → scores unchanged");

    // 3. ChordTones: an A major with E in the bass (open A, E3 ringing) keeps a share of the bonus instead of losing it to E.
    var tones = new ChordDetection.Core.Beats.BeatChordScorer(so with { BassBonus = ChordDetection.Core.Beats.BassBonusMode.ChordTones });
    int Idx(ChordDetection.Core.Beats.BeatChordScorer sc, string name) => sc.States.Select((st, i) => (st, i)).First(x => x.st.Name == name).i;
    double aRoot = baseSc.Scores(beat)[Idx(baseSc, "A")], aTones = tones.Scores(beat)[Idx(tones, "A")];
    double eRoot = baseSc.Scores(beat)[Idx(baseSc, "E")], eTones = tones.Scores(beat)[Idx(tones, "E")];
    Check(aTones > aRoot && Math.Abs(aTones - aRoot - 0.6 * so.BassFifthWeight) < 1e-9 && Math.Abs(eTones - eRoot) < 1e-9,
        $"bass bonus ChordTones: A with E bass gains 0.6 × 5th weight ({aTones - aRoot:0.###}); E keeps its root bonus");

    // 4. ChordTones: a bass note outside the triad earns nothing; the root still counts 1.
    var cBeat = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((0, 1), (4, 1), (7, 1)), Pcs((0, 1)), false, false);
    var offBeat = cBeat with { Bass = Pcs((1, 1)) };
    var noBonusSc = new ChordDetection.Core.Beats.BeatChordScorer(so with { BassRootBonus = 0 });
    Check(Math.Abs(tones.Scores(cBeat)[Idx(tones, "C")] - baseSc.Scores(cBeat)[Idx(baseSc, "C")]) < 1e-9
        && Math.Abs(tones.Scores(offBeat)[Idx(tones, "C")] - noBonusSc.Scores(offBeat)[Idx(noBonusSc, "C")]) < 1e-9,
        "bass bonus ChordTones: root in the bass = the old bonus; a non-chord bass note = no bonus");
}

// ---------- fast-changing chords: alternatives, draft snapping, κ grid, low-band bass, key prior, bass sharpness ----------
{
    double[] Pcs(params (int Pc, double V)[] v) { var c = new double[12]; foreach (var (pc, x) in v) c[pc] += x; double s = c.Sum(); return s > 0 ? [.. c.Select(x => x / s)] : c; }
    var fo = new ChordDetection.Core.Beats.BeatChordOptions { HarmonicDecay = 0.1, BassRootBonus = 0.6, Temperature = 0.05, SelfTransition = 0.97 };

    // 1. "Bm|D/A": Bm and D/A (and plain D, slash ignored for accuracy) are both right; X is left out of every metric.
    var (altSpans, altProblems) = Su.SuiteLabels.Read(["start_sec,end_sec,chord", "0,1,Bm|D/A", "1,2,X", "2,3,G"]);
    Su.SuiteScore AltScore(string label1, string label2) => Su.SuiteMetrics.Measure(altSpans,
        [new Su.PredSpan(0, 1, label1, null), new Su.PredSpan(1, 2, label2, null), new Su.PredSpan(2, 3, "G", null)], null, 3);
    var asBm = AltScore("Bm", "C"); var asD = AltScore("D", "F#m"); var asA = AltScore("A", "C");
    Check(altProblems.Count == 0 && altSpans[0].Alternatives.Count == 1 && asBm.Accuracy == 1 && asD.Accuracy == 1 && asA.Accuracy < 0.6
        && Math.Abs(asBm.ScoredSeconds - 2) < 1e-9 && asBm.PredChanges == asD.PredChanges && Math.Abs(asBm.EvaluatedSeconds - 2) < 1e-9,
        $"fast A: Bm|D/A accepts Bm and D/A (A → {asA.Accuracy:P0}); X is outside accuracy, changes and time");

    // 2. draft boundaries move to the nearest beat (within half a beat), others stay.
    double[] beatsD = [1.428, 2.101, 2.786, 3.448];
    var s1 = Su.DraftSnap.Snap(beatsD, 1.49, 0.33); var s2 = Su.DraftSnap.Snap(beatsD, 2.142, 0.33); var s3 = Su.DraftSnap.Snap(beatsD, 22.3, 0.33);
    Check(s1 == (1.428, true) && s2 == (2.101, true) && s3 == (22.3, false), "fast A: draft boundaries snap to the nearest app beat; none near → unchanged");

    // 5. C: stay from κ gives that κ back; a smaller κ never gives fewer changes.
    double StayOfK(double k) => Math.Exp(k / fo.Temperature) / (24 + Math.Exp(k / fo.Temperature));
    double KOfStay(double st) => fo.Temperature * Math.Log(24 * st / (1 - st));
    double[] kGrid = [0.333, 0.2, 0.13, 0.066, 0.033];
    var rngC = new Random(5);
    var featsC = Enumerable.Range(0, 64).Select(i =>
    {
        int root = (i / 1 % 4) switch { 0 => 0, 1 => 7, 2 => 9, _ => 5 };
        var ch = new double[12]; foreach (int iv in new[] { 0, 4, 7 }) ch[(root + iv + (root == 9 && iv == 4 ? -1 : 0)) % 12] = 0.25;
        for (int k = 0; k < 12; k++) ch[k] += rngC.NextDouble() * 0.6;
        return new ChordDetection.Core.Beats.BeatFeature(i * 0.5, i * 0.5 + 0.5, ch, new double[12], false, false);
    }).ToList();
    var scC = new ChordDetection.Core.Beats.BeatChordScorer(fo);
    var probsC = featsC.Select(scC.Probabilities).ToList();
    int Changes(double k)
    {
        var path = ChordDetection.Core.Beats.BeatChordViterbi.Decode(probsC, scC.States, fo with { SelfTransition = StayOfK(k) });
        return path.Zip(path.Skip(1)).Count(p => p.First != p.Second);
    }
    var changesC = kGrid.Select(Changes).ToList();
    Check(kGrid.All(k => Math.Abs(KOfStay(StayOfK(k)) - k) < 1e-9) && changesC.Zip(changesC.Skip(1)).All(p => p.Second >= p.First),
        $"fast C: κ from the stay formula matches; changes as κ falls {string.Join(" ≤ ", changesC)}");

    // 6. C: the temperature is fixed, so a beat's shown probabilities do not depend on κ.
    var pA = new ChordDetection.Core.Beats.BeatChordScorer(fo with { SelfTransition = StayOfK(0.333) }).Probabilities(featsC[3]);
    var pB = new ChordDetection.Core.Beats.BeatChordScorer(fo with { SelfTransition = StayOfK(0.033) }).Probabilities(featsC[3]);
    Check(pA.SequenceEqual(pB), "fast C: a beat's probabilities are the same at κ 0.333 and 0.033");

    // 7–8. D: pure tones in the low band land on their own pitch class.
    float[] Tone(double hz, double seconds = 2) => [.. Enumerable.Range(0, (int)(seconds * 22050)).Select(i => (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / 22050.0)))];
    double[] LowOf(float[] x) => ChordDetection.Core.Beats.LowBandBass.PerBeat(x, 22050, [(0.0, 2.0)])[0];
    var e2 = LowOf(Tone(82.41)); var f2 = LowOf(Tone(87.31)); var a2 = LowOf(Tone(110.0));
    int Arg(double[] v) => Array.IndexOf(v, v.Max());
    Check(Arg(e2) == 4 && Arg(f2) == 5 && e2[5] < 0.1 * e2[4] && f2[4] < 0.1 * f2[5], $"fast D: E2 and F2 tones fall in separate bands (E2: F/E = {e2[5] / e2[4]:0.000})");
    Check(Arg(a2) == 9, "fast D: an A2 tone makes A the largest bass pitch class");

    // 9. E: λ = 0 → the same scores as without the key prior.
    var keyFeats = featsC.Take(8).ToList();
    var pen0 = ChordDetection.Core.Beats.KeyPrior.Penalties(keyFeats, scC, 0)!;
    Check(pen0.All(v => v == 0) && keyFeats.All(f => scC.Scores(f, pen0).SequenceEqual(scC.Scores(f))), "fast E: λ = 0 → scores unchanged");

    // 10. E: an A major chroma → A major on top; G (♭VII) is penalised less than Gm.
    var aMajor = new double[12]; foreach (var (pc, w) in new[] { (9, 6.35), (11, 3.48), (1, 4.38), (2, 4.09), (4, 5.19), (6, 3.66), (8, 2.88) }) aMajor[pc] = w;
    var keys = ChordDetection.Core.Beats.KeyPrior.TopKeys(aMajor);
    var penA = ChordDetection.Core.Beats.KeyPrior.Penalties(keys, scC, 0.02);
    int iG = scC.States.ToList().FindIndex(x => x.Name == "G"), iGm = scC.States.ToList().FindIndex(x => x.Name == "Gm"), iAk = scC.States.ToList().FindIndex(x => x.Name == "A");
    Check(keys[0].Key == 9 && penA[iG] < penA[iGm] && penA[iAk] < penA[iG], $"fast E: A major chroma → key {keys[0].Key}; penalty A {penA[iAk]:0.000} < G {penA[iG]:0.000} < Gm {penA[iGm]:0.000}");

    // F: γ = 1 → the same bass and scores; a larger γ widens the gap between the strongest bass note and the rest.
    double[] bassF = [0, 0, 0.8, 0, 0, 0, 0, 0, 0, 0.15, 0, 1.0];
    var bf = new ChordDetection.Core.Beats.BeatFeature(0, 0.5, Pcs((11, 1), (2, 1), (6, 1), (9, 2)), bassF, false, false);
    var g1 = new ChordDetection.Core.Beats.BeatChordScorer(fo with { BassSharpness = 1 });
    double Share(double g) { var b = ChordDetection.Core.Beats.BeatChordScorer.Sharpen(bassF, g); return b[11] / b.Sum() - b[2] / b.Sum(); }
    Check(ReferenceEquals(ChordDetection.Core.Beats.BeatChordScorer.Sharpen(bassF, 1), bassF) && g1.Scores(bf).SequenceEqual(scC.Scores(bf))
        && Share(2) > Share(1) && Share(3) > Share(2), $"fast F: γ = 1 unchanged; B − D share {Share(1):0.00} → {Share(2):0.00} → {Share(3):0.00} (γ 1, 2, 3)");
}

// ---------- change-speed presets and beat regularisation ----------
{
    var po = new ChordDetection.Core.Beats.BeatChordOptions { HarmonicDecay = 0.1, BassRootBonus = 0.6, Temperature = 0.05, SelfTransition = 0.97 };
    var CS = ChordDetection.Core.Beats.ChangeSpeed.Fast;
    bool kOk = new[] { (ChordDetection.Core.Beats.ChangeSpeed.Slow, 0.5), (ChordDetection.Core.Beats.ChangeSpeed.Normal, 0.333), (CS, 0.2) }.All(x =>
    {
        var o = ChordDetection.Core.Beats.ChangeSpeeds.Apply(po, x.Item1);
        return Math.Abs(ChordDetection.Core.Beats.ChangeSpeeds.KappaOf(o.Temperature, o.SelfTransition) - x.Item2) < 1e-9
            && o == po with { Stay = ChordDetection.Core.Beats.StayMode.Fixed, SelfTransition = o.SelfTransition };
    });
    Check(kOk && ReferenceEquals(ChordDetection.Core.Beats.ChangeSpeeds.Apply(po, ChordDetection.Core.Beats.ChangeSpeed.Default), po),
        "speed presets: κ 0.5 / 0.333 / 0.2 change only the stay; Default leaves the options unchanged");

    // Rerunning only the Viterbi on kept scores gives the same chords as a full run with the preset.
    int fr = 3 * 86, nbins = 88;
    var rngP = new Random(21);
    var noteP = new float[fr * nbins]; var onsetP = new float[fr * nbins];
    for (int i = 0; i < noteP.Length; i++) { noteP[i] = (float)Math.Pow(rngP.NextDouble(), 4); onsetP[i] = (float)Math.Pow(rngP.NextDouble(), 8); }
    var actP = new NoteActivations(noteP, onsetP);
    var pipeP = new ChordDetection.Core.Beats.BeatChordPipeline(po);
    var ctxP = pipeP.Prepare(actP, [], fr / 86.0);
    var scoresP = pipeP.Score(ctxP, actP, [], [], fr / 86.0);
    bool sameAll = Enum.GetValues<ChordDetection.Core.Beats.ChangeSpeed>().All(sp =>
    {
        var o = ChordDetection.Core.Beats.ChangeSpeeds.Apply(po, sp);
        var full = new ChordDetection.Core.Beats.BeatChordPipeline(o).Decide(ctxP, actP, [], [], fr / 86.0);
        var re = pipeP.Decode(scoresP, o);
        return full.Chords.Select(c => (c.Chord.Name, c.StartSeconds)).SequenceEqual(re.Chords.Select(c => (c.Chord.Name, c.StartSeconds)));
    });
    Check(sameAll, "speed presets: Decode on kept scores = Decide with the preset (every speed)");

    // Beat regularisation: noisy equal beats → the line; a tempo change → keptBeats.
    var rngB = new Random(3);
    var noisy = Enumerable.Range(0, 20).Select(i => 1.0 + 0.65 * i + (rngB.NextDouble() - 0.5) * 0.08).ToList();
    var reg = ChordDetection.Core.Beats.BeatRegularizer.Regularize(noisy, 0.2, out double w1);
    var steps = reg.Zip(reg.Skip(1), (a, b) => b - a).ToList();
    var change = Enumerable.Range(0, 10).Select(i => 0.65 * i).Concat(Enumerable.Range(1, 10).Select(i => 0.65 * 9 + 0.45 * i)).ToList();
    var keptBeats = ChordDetection.Core.Beats.BeatRegularizer.Regularize(change, 0.2, out double w2);
    Check(!ReferenceEquals(reg, noisy) && steps.Max() - steps.Min() < 1e-9 && ReferenceEquals(keptBeats, change),
        $"beat regularisation: noisy equal beats → equal spacing (worst {w1:P0}); a tempo change ({w2:P0}) → keptBeats");
}

// ---------- bar lines from estimated beats follow the beats, not the tempo estimate ----------
{
    // Beats played at 92 BPM from 1.428 s, the tempo estimate says 90.72 (as code.wav): the lines must not drift.
    var played = Enumerable.Range(0, 40).Select(k => 1.428 + k * 60 / 92.0).ToList();
    var est = new ChordDetection.Core.Beats.BeatTimeline(played, 90.72, 4, 0, Estimated: true);
    var g = est.ToBarGrid()!;
    double worst = played.Select((t, k) => Math.Abs(g.OffsetSeconds + k * g.BeatSeconds - t) / g.BeatSeconds).Max();
    Check(Math.Abs(g.Bpm - 92) < 0.01 && Math.Abs(g.OffsetSeconds - 1.428) < 1e-6 && worst < 0.01,
        $"bar lines: estimated beats at 92 BPM with a tempo estimate of 90.72 → grid {g.Bpm:0.00} BPM, worst {worst:0.000} beat");
    // A beat missed by the tracker (a gap of two beats) does not bend the line.
    var missed = played.Where((_, k) => k != 17).ToList();
    var gm = new ChordDetection.Core.Beats.BeatTimeline(missed, 90.72, 4, 0, Estimated: true).ToBarGrid()!;
    Check(Math.Abs(gm.Bpm - 92) < 0.01 && Math.Abs(gm.OffsetSeconds - 1.428) < 1e-6, "bar lines: a missed beat keeps the fitted tempo and bar 1");
    // Known grids keep their own tempo and bar 1 (recorded with the drums / click).
    var recorded = new BarGrid(92, 4, 0.3);
    var back = ChordDetection.Core.Beats.BeatTimeline.FromBarGrid(recorded, 30).ToBarGrid()!;
    Check(back.Bpm == 92 && Math.Abs(back.OffsetSeconds - 0.3) < 1e-9, "bar lines: a recorded grid is drawn with its own tempo and bar 1");
}

// ---------- saved settings of the chord page: an older file does not hide new detection defaults ----------
{
    static ChordDetection.App.Services.ChordPageSettings Read(string json) =>
        System.Text.Json.JsonSerializer.Deserialize<ChordDetection.App.Services.ChordPageSettings>(json)!.Migrated();
    var old = Read("""{"TimelineSeconds":10,"ShowDegrees":true,"LineDivision":16,"TuningHz":442,"Sensitivity":"Loose","Pipeline":"Notes","ChordNameStyle":"TriadWithBass","ChangeSpeed":"Slow"}""");
    Check(old.Sensitivity is null && old.ChangeSpeed is null && old is { TimelineSeconds: 10, ShowDegrees: true, LineDivision: 16, TuningHz: 442, ChordNameStyle: "TriadWithBass" },
        "settings: a file without a version loses the judgement settings and keeps the display settings and the tuning");
    var now = old with { ChangeSpeed = "Slow", Sensitivity = "Loose" };
    Check(Read(System.Text.Json.JsonSerializer.Serialize(now)) is { ChangeSpeed: "Slow", Sensitivity: "Loose", Version: ChordDetection.App.Services.ChordPageSettings.CurrentVersion },
        "settings: a choice saved with the current version is kept");

    // 検出の感度 is fixed at 標準: files from earlier builds with "Strict" / "Loose" still read, and the analysis uses 標準.
    var strictV1 = Read("""{"Version":1,"TuningHz":442,"Sensitivity":"Strict","ChangeSpeed":"Fast"}""");
    var looseV1 = Read("""{"Version":1,"Sensitivity":"Loose","ChangeSpeed":"Slow"}""");
    var looseV0 = Read("""{"TuningHz":440,"Sensitivity":"Loose","ChangeSpeed":"Fast"}""");
    Check(strictV1 is { TuningHz: 442, ChangeSpeed: "Fast" } && looseV1 is { ChangeSpeed: "Slow" } && looseV0.ChangeSpeed is null,
        "settings: old files with Strict / Loose still read; the change speed is kept as before (version 1) or reset (no version)");
    Check(new[] { strictV1.Sensitivity, looseV1.Sensitivity, looseV0.Sensitivity, "Normal", null, "Bogus" }
            .All(s => ChordDetection.App.Services.ChordPageSettings.SensitivityFor(s) == DetectionSensitivity.Normal),
        "settings: every saved sensitivity (Strict, Loose, Normal, none, unknown) is analysed at 標準");
}

// ---------- per-song settings (曲ごとの設定) ----------
{
    // A temporary folder: the checks never touch the app's own settings files.
    string settingsDir = Path.Combine(Path.GetTempPath(), "rakufector-checks-" + Guid.NewGuid().ToString("N"));
    var store = new ChordDetection.App.Services.SongSettingsStore(settingsDir);
    // No file: Lookup returns null.
    store.Load();
    Check(store.Lookup("/path/to/song.wav", "abc123") is null, "song settings: empty store returns null");

    // Save and look up by path.
    store.Save("/path/to/song.wav", "abc123", "Loose", "Fast");
    var found = store.Lookup("/path/to/song.wav", "abc123");
    Check(found is { Sensitivity: "Loose", ChangeSpeed: "Fast" }, "song settings: saved and loaded by path");

    // Look up by hash (file moved).
    var byHash = store.Lookup("/new/path/song.wav", "abc123");
    Check(byHash is { Sensitivity: "Loose", ChangeSpeed: "Fast" }, "song settings: found by hash after file move");
    // The path should be updated.
    Check(store.Lookup("/new/path/song.wav", "abc123") is { Path: "/new/path/song.wav" }, "song settings: path updated after hash lookup");

    // Same name, different hash (re-recorded): settings kept, hash updated.
    store.Save("/new/path/song.wav", "hash_v1", "Strict", "Slow");
    store.Lookup("/new/path/song.wav", "hash_v2"); // re-recorded
    var after = store.Lookup("/new/path/song.wav", "hash_v2");
    Check(after is { Sensitivity: "Strict", ChangeSpeed: "Slow", Hash: "hash_v2" }, "song settings: re-recording keeps settings and updates hash");

    // A second song doesn't interfere.
    store.Save("/other/song.wav", "other_hash", "Normal", "Normal");
    Check(store.Lookup("/new/path/song.wav", "hash_v2") is { Sensitivity: "Strict" }
        && store.Lookup("/other/song.wav", "other_hash") is { Sensitivity: "Normal" },
        "song settings: two songs don't interfere");

    // A song saved by an earlier build with 厳しめ: its change speed still applies, its sensitivity is analysed at 標準.
    var (savedSens, savedSpeed) = ChordDetection.App.Services.SongSettingsStore.Resolve(store.Lookup("/new/path/song.wav", "hash_v2"), null);
    Check(savedSens == "Strict" && savedSpeed == "Slow"
            && ChordDetection.App.Services.ChordPageSettings.SensitivityFor(savedSens) == DetectionSensitivity.Normal,
        "song settings: a song saved with Strict keeps its change speed and is analysed at 標準");

    // Hash computation: a small temp file gives a 64-char hex string; missing file gives empty.
    string tmp = Path.GetTempFileName();
    try
    {
        File.WriteAllText(tmp, "hello");
        string hash = ChordDetection.App.Services.SongSettingsStore.ComputeHash(tmp);
        Check(hash.Length == 64, $"song settings: hash is 64 hex chars (got {hash.Length})");
    }
    finally { File.Delete(tmp); }
    Check(ChordDetection.App.Services.SongSettingsStore.ComputeHash("/nonexistent/file.wav") == "",
        "song settings: missing file returns empty hash");

    // Corrupt / missing overrides file doesn't crash.
    var store2 = new ChordDetection.App.Services.SongSettingsStore(Path.Combine(settingsDir, "none"));
    store2.Load(); // no file
    Check(store2.Lookup("/any", "any") is null, "song settings: missing overrides file doesn't crash");

    // Changing a song's settings leaves the common settings (chord-page.json) as they were.
    {
        string dir = Path.Combine(settingsDir, "common");
        var common = new ChordDetection.App.Services.ChordPageSettings
        {
            Version = ChordDetection.App.Services.ChordPageSettings.CurrentVersion, Sensitivity = "Normal", ChangeSpeed = "Normal", TuningHz = 440,
        };
        common.Save(dir);
        string before = File.ReadAllText(Path.Combine(dir, "chord-page.json"));
        // As the page does: a song is open, its settings are changed, then the save timer writes both files.
        var loaded = ChordDetection.App.Services.ChordPageSettings.Load(dir);
        var songs = new ChordDetection.App.Services.SongSettingsStore(dir);
        songs.Load();
        var onPage = loaded! with { Sensitivity = "Loose", ChangeSpeed = "Fast" };
        onPage.ForCommonFile(songOpen: true, loaded).Save(dir);
        songs.Save("/songs/a.wav", "hash_a", onPage.Sensitivity, onPage.ChangeSpeed);
        bool unchanged = File.ReadAllText(Path.Combine(dir, "chord-page.json")) == before
            && ChordDetection.App.Services.ChordPageSettings.Load(dir) is { Sensitivity: "Normal", ChangeSpeed: "Normal" };
        var reread = new ChordDetection.App.Services.SongSettingsStore(dir);
        reread.Load();
        // Display settings changed meanwhile still reach the common file; with no song open the judgement settings do too.
        var display = onPage with { TuningHz = 442 };
        display.ForCommonFile(songOpen: true, loaded).Save(dir);
        bool displayKept = ChordDetection.App.Services.ChordPageSettings.Load(dir) is { TuningHz: 442, Sensitivity: "Normal", ChangeSpeed: "Normal" };
        bool noSong = onPage.ForCommonFile(songOpen: false, loaded) is { Sensitivity: "Loose", ChangeSpeed: "Fast" };
        Check(unchanged && reread.Lookup("/songs/a.wav", "hash_a") is { Sensitivity: "Loose", ChangeSpeed: "Fast" } && displayKept && noSong,
            "song settings: changing a song's settings leaves 感度 and 切り替えの速さ of chord-page.json unchanged (the song keeps its own)");
    }

    // A broken chord-song-overrides.json: no crash, the common settings are used.
    {
        string dir = Path.Combine(settingsDir, "broken");
        Directory.CreateDirectory(dir);
        var common = new ChordDetection.App.Services.ChordPageSettings
        {
            Version = ChordDetection.App.Services.ChordPageSettings.CurrentVersion, Sensitivity = "Strict", ChangeSpeed = "Slow",
        };
        string[] broken = ["{\"Songs\":[{\"Path\":\"/songs/a.wav\",", "not json", "", "[1,2]", "{\"Songs\":[null]}", "{\"Songs\":null}", "null",
            "{\"Songs\":[{\"Path\":null,\"Hash\":null,\"Sensitivity\":\"Loose\"}]}", "\u0000\u0001"];
        var failures = new List<string>();
        foreach (string text in broken)
        {
            File.WriteAllText(Path.Combine(dir, "chord-song-overrides.json"), text);
            try
            {
                var songs = new ChordDetection.App.Services.SongSettingsStore(dir);
                songs.Load();
                var entry = songs.Lookup("/songs/a.wav", "hash_a");
                if (ChordDetection.App.Services.SongSettingsStore.Resolve(entry, common) != ("Strict", "Slow")) failures.Add($"{text}: not the common settings");
                songs.Save("/songs/a.wav", "hash_a", "Loose", "Fast"); // the next save writes a good file again
                var again = new ChordDetection.App.Services.SongSettingsStore(dir);
                again.Load();
                if (again.Lookup("/songs/a.wav", "hash_a") is not { Sensitivity: "Loose", ChangeSpeed: "Fast" }) failures.Add($"{text}: not rewritten");
            }
            catch (Exception ex) { failures.Add($"{text}: {ex.GetType().Name}"); }
        }
        Check(failures.Count == 0 && ChordDetection.App.Services.SongSettingsStore.Resolve(null, null) == ("Normal", "Normal"),
            $"song settings: a broken chord-song-overrides.json does not crash and the common settings are used ({broken.Length} kinds){(failures.Count > 0 ? ": " + string.Join("; ", failures) : "")}");
    }
    // Recording after a song was opened: from the start of the recording, changes are not the previous song's.
    {
        string dir = Path.Combine(settingsDir, "recording");
        var common = new ChordDetection.App.Services.ChordPageSettings
        {
            Version = ChordDetection.App.Services.ChordPageSettings.CurrentVersion, Sensitivity = "Normal", ChangeSpeed = "Normal",
        };
        common.Save(dir);
        var songs = new ChordDetection.App.Services.SongSettingsStore(dir);
        songs.Load();
        bool openedNone = songs.Open("/songs/a.wav", "hash_a") is null && songs.HasOpenSong;
        songs.SaveForOpenSong("Loose", "Fast"); // song A gets its own settings
        songs.Close();                          // a recording starts
        bool closed = !songs.HasOpenSong;
        songs.SaveForOpenSong("Strict", "Slow"); // changed while recording: nothing for a song
        var onPage = common with { Sensitivity = "Strict", ChangeSpeed = "Slow" };
        var written = onPage.ForCommonFile(songs.HasOpenSong, common); // …but the common settings take it
        written.Save(dir);
        var reread = new ChordDetection.App.Services.SongSettingsStore(dir);
        reread.Load();
        bool aKept = reread.Lookup("/songs/a.wav", "hash_a") is { Sensitivity: "Loose", ChangeSpeed: "Fast" };
        bool commonTook = ChordDetection.App.Services.ChordPageSettings.Load(dir) is { Sensitivity: "Strict", ChangeSpeed: "Slow" };
        // The recording stops: the take opens with the common settings, and its changes are its own, not A's.
        var takeEntry = songs.Open("/rec/rec_1.wav", "hash_rec");
        bool takeCommon = ChordDetection.App.Services.SongSettingsStore.Resolve(takeEntry, written) == ("Strict", "Slow");
        songs.SaveForOpenSong("Normal", "Fast");
        reread = new ChordDetection.App.Services.SongSettingsStore(dir);
        reread.Load();
        bool takeOwn = reread.Lookup("/rec/rec_1.wav", "hash_rec") is { Sensitivity: "Normal", ChangeSpeed: "Fast" }
            && reread.Lookup("/songs/a.wav", "hash_a") is { Sensitivity: "Loose", ChangeSpeed: "Fast" };
        Check(openedNone && closed && aKept && commonTook && takeCommon && takeOwn,
            "song settings: after a recording starts, changes go to the common settings and not to the song opened before; the take then has its own");
    }
    try { Directory.Delete(settingsDir, true); } catch (IOException) { }
}

// ---------- trained brush-stroke detector ----------
{
    const int sr = BasicPitchConstants.SampleRate;
    // Chord, brush, brush, brush on the 16th notes of 125 BPM (0.12 s) from 0.5 s on: tones and Noisy.AddBrush.
    const double one = 0.5, cell = 0.12;
    var rng = new Random(5);
    var x = new float[(int)(5.5 * sr)];
    var strokes = new List<(double Time, bool Brush)>();
    for (int n = 0; n < 40; n++)
    {
        double t = one + n * cell;
        strokes.Add((t, n % 4 != 0));
        if (n % 4 != 0) { Noisy.AddBrush(x, (int)(t * sr), 0.3f, rng); continue; }
        for (int i = 0; i < (int)(cell * sr); i++)
            foreach (double f in new[] { 220.0, 261.6, 329.6 }) x[(int)(t * sr) + i] += (float)(0.15 * Math.Sin(2 * Math.PI * f * i / sr));
    }
    int frames = (int)(5.5 * BasicPitchConstants.FramesPerSecond);
    var note = new float[frames * 88];
    var onset = new float[frames * 88];
    for (int i = 0; i < note.Length; i++) { note[i] = (float)rng.NextDouble() * 0.3f; onset[i] = (float)rng.NextDouble() * 0.2f; }
    for (int f = 0; f < frames; f++)
    {
        int c = (int)Math.Floor((BasicPitchConstants.FrameToSeconds(f) - one) / cell);
        if (c >= 0 && c < 40 && c % 4 == 0) foreach (int midi in new[] { 57, 60, 64 }) note[f * 88 + midi - 21] = 0.9f;
    }
    var act = new NoteActivations(note, onset);
    var bf = ChordDetection.Core.Signal.BrushFeatures.Compute(act, x);

    var pattern = Su.BrushPattern.Read("""{"bpm":125,"beatsPerBar":4,"barOneSeconds":0.5,"pattern":"CBBB"}""");
    var labels = Su.BrushLabels.Of(Su.BrushTakeKind.Mix, bf.Times, [.. bf.Times.Select(_ => -20.0)], [.. strokes.Select(s => s.Time)], pattern, new Su.BrushLabelOptions());
    bool right = true;
    int used = 0;
    for (int f = 0; f < frames; f++)
    {
        double t = bf.Times[f];
        int k = strokes.FindLastIndex(s => s.Time <= t);
        if (k < 0 && labels[f] != Su.BrushLabels.Unused) right = false;
        if (k < 0 || t >= one + 40 * cell || labels[f] == Su.BrushLabels.Unused) continue;
        used++;
        right &= (labels[f] == Su.BrushLabels.Brush) == strokes[k].Brush && t - strokes[k].Time >= 0.02 - 1e-9;
    }
    Check(right && used > 200, $"brush labels: every used frame of a made-up take lies on the 16th note it was played on ({used} frames)");

    var ranged = Su.BrushPattern.Read("""{"margin":0.3,"ranges":[{"from":1,"to":3,"kind":"C"},{"from":3,"to":5,"kind":"b"}]}""");
    Check(ranged.At(0.5) == '-' && ranged.At(1.2) == '-' && ranged.At(2) == 'C' && ranged.At(2.8) == '-' && ranged.At(4) == 'B' && ranged.At(5.5) == '-'
        && Math.Abs(ranged.ToBoundary(2.9) - 0.1) < 1e-9, "brush labels: time ranges give their letter, nothing outside them and nothing within the margin of an edge");

    var take = new Su.BrushTrainTake("mix_01.wav", "20000101", bf, labels);
    var clf = Su.BrushTrainer.Fit([take], ChordDetection.Core.Signal.BrushFeatures.Default, 3, 10);
    var p1 = clf.Probabilities(bf);
    var p2 = ChordDetection.Core.Signal.BrushClassifier.FromJson(clf.ToJson()).Probabilities(bf);
    Check(p1.SequenceEqual(p2), "brush weights: saved and read back, they give exactly the same probabilities");

    var bo = DetectionProfiles.Beats(DetectionSensitivity.Normal);
    var so = DetectionProfiles.StrokeQuality(DetectionSensitivity.Normal);
    ChordDetection.Core.Beats.BeatContext Prepare(ChordDetection.Core.Beats.BrushDetectorMode m, ChordDetection.Core.Signal.BrushClassifier? w) =>
        new ChordDetection.Core.Beats.BeatChordPipeline(bo with { BrushDetector = m }, null, so) { BrushWeights = w }.Prepare(act, x, 5.5);
    var soft = Prepare(ChordDetection.Core.Beats.BrushDetectorMode.Soft, clf);
    Check(soft.BrushCurve!.Probability.SequenceEqual(p1) && soft.BrushCurve.Times.SequenceEqual(bf.Times), "brush features: the app's way gives the same values as the training");
    Check(Prepare(ChordDetection.Core.Beats.BrushDetectorMode.Hard, clf).Brushes.SequenceEqual(soft.BrushCurve.Spans(clf.Threshold)), "brush detector Hard: the spans above the threshold are the brush strokes");

    var off = Prepare(ChordDetection.Core.Beats.BrushDetectorMode.Off, null);
    Check(!File.Exists(ChordDetection.Core.Signal.BrushClassifier.DefaultPath) && bo.BrushDetector == ChordDetection.Core.Beats.BrushDetectorMode.Off
        && new[] { ChordDetection.Core.Beats.BrushDetectorMode.Hard, ChordDetection.Core.Beats.BrushDetectorMode.Soft }.Select(m => Prepare(m, null)).All(c => c.BrushCurve is null && c.Brushes.SequenceEqual(off.Brushes)),
        "brush detector: off by default, and without a weights file Hard and Soft behave as Off");

    var fc = ChordDetection.Core.Beats.FrameChroma.FromActivations(act, bo);
    var unweighted = ChordDetection.Core.Beats.BeatAggregator.Aggregate(fc, off.Units, off.Onsets, x, off.Brushes, bo);
    var ones = ChordDetection.Core.Beats.BeatAggregator.AggregateWeighted(fc, off.Units, off.Onsets, x, off.Brushes, [.. fc.Times.Select(_ => 1.0)], bo);
    Check(unweighted.Count > 0 && unweighted.Zip(ones).All(z => z.First.Chroma.SequenceEqual(z.Second.Chroma) && z.First.Bass.SequenceEqual(z.Second.Bass) && z.First.IsSilent == z.Second.IsSilent),
        "weighted median: all weights 1 give exactly the plain medians");
}

// ---------- brush detector: the evaluation cut in time (frames around the cut are in neither part) ----------
{
    int n = 1000, fc = ChordDetection.Core.Signal.BrushFeatures.Count; // 10 s of frames, 10 ms splitApart
    var rng = new Random(11);
    double[] times = [.. Enumerable.Range(0, n).Select(i => 0.3 + i * 0.01)];
    var labels = new sbyte[n];
    for (int i = 0; i < n; i++)
        labels[i] = i % 7 == 3 ? Su.BrushLabels.Unused : (int)(times[i] / 0.4) % 2 == 0 ? Su.BrushLabels.Brush : Su.BrushLabels.Chord;
    var values = new double[n * fc];
    for (int i = 0; i < n; i++)
        for (int k = 0; k < fc; k++) values[i * fc + k] = rng.NextDouble() + (labels[i] == Su.BrushLabels.Brush ? 0.4 * (k % 3) : 0);
    var take = new Su.BrushTrainTake("brush_only_02.wav", "20000101", new ChordDetection.Core.Signal.BrushFrames(times, values), labels);
    var (trainPart, testPart, cut) = Su.BrushTimeSplit.Split(take);
    bool splitApart = true, splitKept = true;
    int inGap = 0;
    for (int i = 0; i < n; i++)
    {
        bool tr = trainPart.Labels[i] != Su.BrushLabels.Unused, te = testPart.Labels[i] != Su.BrushLabels.Unused;
        bool near = times[i] >= cut.Cut - 0.5 && times[i] <= cut.Cut + 0.5;
        if (near && labels[i] != Su.BrushLabels.Unused) inGap++;
        splitApart &= !(tr && te) && !(near && (tr || te)) && (!tr || times[i] < cut.Cut - 0.5) && (!te || times[i] > cut.Cut + 0.5);
        splitKept &= labels[i] == Su.BrushLabels.Unused ? !tr && !te : near || (tr ? trainPart.Labels[i] == labels[i] : te && testPart.Labels[i] == labels[i]);
    }
    double first = times[Array.FindIndex(labels, l => l != Su.BrushLabels.Unused)], last = times[Array.FindLastIndex(labels, l => l != Su.BrushLabels.Unused)];
    Check(splitApart && inGap > 0 && cut.Dropped == inGap && Math.Abs(cut.Cut - (first + 0.7 * (last - first))) < 1e-9
        && cut.TrainFrames + cut.TestFrames + cut.Dropped == labels.Count(l => l != Su.BrushLabels.Unused),
        "brush time split: no frame within 0.5 s of the cut (70 %) is in the training or the test part");
    Check(splitKept, "brush time split: every other labelled frame keeps its label in exactly one part, unused frames stay unused");
    var (_, _, wide) = Su.BrushTimeSplit.Split(take, 0.7, 2.0);
    Check(Math.Abs(wide.TrainEnd - (wide.Cut - 1)) < 1e-9 && Math.Abs(wide.TestStart - (wide.Cut + 1)) < 1e-9 && wide.Dropped > cut.Dropped,
        "brush time split: the dropped width can be set (2 s drops more than the default 1 s)");
    // Changing everything after the start of the test part does not change the weights: the test part is not trained on.
    var features = ChordDetection.Core.Signal.BrushFeatures.Default;
    var w1 = Su.BrushTrainer.Fit([trainPart], features, 3, 1);
    var spoiled = (double[])values.Clone();
    for (int i = 0; i < n; i++) if (times[i] > cut.TestStart) for (int k = 0; k < fc; k++) spoiled[i * fc + k] = 100 + rng.NextDouble();
    var w2 = Su.BrushTrainer.Fit([trainPart with { Frames = new ChordDetection.Core.Signal.BrushFrames(times, spoiled) }], features, 3, 1);
    Check(w1.Weights.SequenceEqual(w2.Weights) && w1.Bias == w2.Bias && w1.Mean.SequenceEqual(w2.Mean),
        "brush time split: the frames of the test part do not reach the training (weights and means unchanged)");
}

// ---------- brush detector: recording setup check and the spliced comparison ----------
{
    int n = 800, fc = ChordDetection.Core.Signal.BrushFeatures.Count;
    double[] times = [.. Enumerable.Range(0, n).Select(i => 0.2 + i * 0.01)];
    Su.BrushTrainTake Brushes(string name, string day, int seed, double shift)
    {
        var rng = new Random(seed);
        var v = new double[n * fc];
        for (int i = 0; i < v.Length; i++) v[i] = rng.NextDouble() + shift;
        return new Su.BrushTrainTake(name, day, new ChordDetection.Core.Signal.BrushFrames(times, v),
            [.. Enumerable.Range(0, n).Select(i => i % 9 == 4 ? Su.BrushLabels.Unused : Su.BrushLabels.Brush)]);
    }
    var features = ChordDetection.Core.Signal.BrushFeatures.Default;
    var same = Su.BrushEnvCheck.Run([Brushes("brush_only_01.wav", "20000101", 1, 0)], [Brushes("brush_only_02.wav", "20000102", 2, 0)], features, 3);
    var apartDays = Su.BrushEnvCheck.Run([Brushes("brush_only_01.wav", "20000101", 1, 0)], [Brushes("brush_only_02.wav", "20000102", 2, 0.5)], features, 3);
    Check(!same.Suspect && same.Separation < 0.7 && apartDays.Suspect && apartDays.Separation >= 0.9,
        $"brush env check: the same setup cannot be told apart (AUC {same.Auc:0.00}), a shifted one is flagged (AUC {apartDays.Auc:0.00})");
    Check(Su.BrushTimeSplit.Auc([(0.1, false), (0.3, true), (0.35, false), (0.8, true)]) == 0.75
        && Su.BrushTimeSplit.Auc([(0.5, true), (0.5, false)]) == 0.5, "brush env check: AUC by ranks, ties count half");

    // Splice: chord windows of 2 s and brush windows of 1 s, only from the test parts.
    sbyte[] Kind(sbyte l) => [.. Enumerable.Range(0, n).Select(i => i % 11 == 5 ? Su.BrushLabels.Unused : l)];
    var chordTake = new Su.BrushTrainTake("chord_only_01.wav", "20000101", new ChordDetection.Core.Signal.BrushFrames(times, new double[n * fc]), Kind(Su.BrushLabels.Chord));
    var brushTake = new Su.BrushTrainTake("brush_only_02.wav", "20000101", new ChordDetection.Core.Signal.BrushFrames(times, new double[n * fc]), Kind(Su.BrushLabels.Brush));
    var (_, chordTest, chordCut) = Su.BrushTimeSplit.Split(chordTake, 0.5);
    var (_, brushTest, brushCut) = Su.BrushTimeSplit.Split(brushTake, 0.5);
    var plan = Su.BrushSplice.Plan([chordTest], [brushTest]);
    bool alternate = plan.Count > 0 && plan.Count % 2 == 0 && plan.Select((p, i) => p.Brush == (i % 2 == 1)
        && Math.Abs(p.Length - (p.Brush ? 1.0 : 2.0)) < 1e-9 && Math.Abs(p.At - (i / 2 * 3.0 + (p.Brush ? 2 : 0))) < 1e-9).All(x => x);
    bool testOnly = plan.All(p => p.Source > (p.Brush ? brushCut : chordCut).TestStart && p.Source + p.Length <= times[^1] + 1e-9);
    Check(alternate && testOnly, $"brush splice: {plan.Count / 2} times 4 chord beats then 2 brush beats, every piece from the test part");
    var audio = Su.BrushSplice.Audio(plan, [Enumerable.Repeat(0.5f, 9 * 22050).ToArray(), Enumerable.Repeat(-0.5f, 9 * 22050).ToArray()], 22050);
    Check(audio.Length == (int)Math.Round(plan.Count / 2 * 3.0 * 22050) && audio[22050] == 0.5f && audio[(int)(2.5 * 22050)] == -0.5f && Math.Abs(audio[2 * 22050]) < 0.01f
        && Su.BrushSplice.Beats(plan).Beats.Count == plan.Count / 2 * 6 + 1, "brush splice: the audio and the beats follow the plan, joins fade to silence");
    ChordDetection.Core.Beats.BeatRow Row(string top1, double p1, double p2) => new(0, 0, 0.5, new double[12], new double[12], false, true, top1, p1, "G", p2, top1);
    Check(Su.BrushSplice.Judge(Row("C", 0.5, 0.2), "C") == Su.BrushSplice.Keep.Kept && Su.BrushSplice.Judge(Row("Am", 0.5, 0.2), "C") == Su.BrushSplice.Keep.Lost
        && Su.BrushSplice.Judge(Row("C", 0.04, 0.04), "C") == Su.BrushSplice.Keep.Tied, "brush splice: a tie for first (all the same) never counts as kept");
}

// ---------- beat-wise: the detected notes shown for a chord (display only) ----------
{
    double[] Pc(params int[] pcs) { var v = new double[12]; foreach (int p in pcs) v[p] = 1; return v; }
    double[] all = [.. Enumerable.Repeat(1.0, 12)];
    ChordDetection.Core.Beats.BeatFeature Beat(int i, double[] bass, bool brush = false, bool silent = false) =>
        new(i * 0.5, i * 0.5 + 0.5, brush ? all : Pc(0, 4, 7), bass, silent, brush);
    // Beats 0-1: C chord with C2 and E3 G3 C4 (and E2 in the bass chroma of the brush beats); beats 2-3: brush strokes with every note.
    var beats = new List<ChordDetection.Core.Beats.BeatFeature> { Beat(0, Pc(0)), Beat(1, Pc(0)), Beat(2, Pc(4), brush: true), Beat(3, Pc(4), brush: true) };
    beats[2] = beats[2] with { Bass = [.. Pc(4).Select(x => 10 * x)] };
    var noteEvents = new List<NoteEvent> { new(0, 1.0, 36, 0.8), new(0, 1.0, 52, 0.6), new(0, 1.0, 55, 0.6), new(0, 0.5, 60, 0.5) };
    noteEvents.AddRange(Enumerable.Range(0, 12).Select(p => new NoteEvent(1.0, 2.0, 64 + p, 0.9)));
    var seg = ChordDetection.Core.Beats.BeatChordPipeline.DisplaySegment(beats, 0, 4, noteEvents);
    Check(seg.Notes.Select(n => n.Pitch).SequenceEqual([36, 52, 55, 60]) && seg.BassPitch == 48 && seg.StartSeconds == 0 && seg.EndSeconds == 2,
        "beat display: the notes are the decoded notes with their octaves, brush-stroke beats left out of the notes and of the bass");
    Check(Math.Abs(seg.Notes.Single(n => n.Pitch == 60).Coverage - 0.5) < 1e-9 && seg.Notes.Single(n => n.Pitch == 36).Coverage == 1,
        "beat display: coverage is the share of the kept beats a note sounds in");
    var onlyBrush = ChordDetection.Core.Beats.BeatChordPipeline.DisplaySegment(beats, 2, 4, noteEvents);
    var onlySilent = ChordDetection.Core.Beats.BeatChordPipeline.DisplaySegment([Beat(0, Pc(0), silent: true)], 0, 1, noteEvents);
    Check(onlyBrush.Notes.Count == 0 && onlyBrush.BassPitch is null && onlySilent.Notes.Count == 0 && onlySilent.BassPitch is null
        && onlyBrush.StartSeconds == 1 && onlyBrush.EndSeconds == 2, "beat display: a chord of only brush-stroke or silent beats shows no notes and no bass");
    // Soft detector: no beat is marked, the brush-like beat counts by its frame weight.
    var soft = new List<ChordDetection.Core.Beats.BeatFeature> { Beat(0, Pc(0)) with { FrameWeight = 0.9 }, Beat(1, Pc(4)) with { FrameWeight = 0.05 } };
    var softSeg = ChordDetection.Core.Beats.BeatChordPipeline.DisplaySegment(soft, 0, 2,
        [new NoteEvent(0, 0.5, 48, 0.5), new NoteEvent(0.5, 1.0, 49, 0.5)]);
    Check(softSeg.BassPitch == 48 && softSeg.Notes.Single(n => n.Pitch == 49).Weight < 0.1 * softSeg.Notes.Single(n => n.Pitch == 48).Weight,
        "beat display: with the soft brush detector the beats count by their frame weight");
}

Console.WriteLine($"{passed} checks passed");

static bool Throws(Action action) { try { action(); return false; } catch (ArgumentOutOfRangeException) { return true; } }

/// <summary>Pitch model stand-in for checks that feed notes directly.</summary>
sealed class SilentModel : IPitchModel
{
    public NoteActivations Predict(float[] monoAudio, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => NoteActivations.Empty;
    public void Dispose() { }
}
