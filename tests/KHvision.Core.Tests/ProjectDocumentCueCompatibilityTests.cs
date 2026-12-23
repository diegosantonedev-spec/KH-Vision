using System.Text.Json;
using KHvision.Core.Cues;
using KHvision.Core.Enums;
using KHvision.Core.Models;
using Xunit;

namespace KHvision.Core.Tests;

public sealed class ProjectDocumentCueCompatibilityTests
{
    [Fact]
    public void LegacyV06ProjectJson_WithoutShowCueSheet_DeserializesCleanly()
    {
        const string legacyJson = """
            {
              "SchemaVersion": 1,
              "ProjectName": "Assemblea Domenica",
              "SavedAtUtc": "2026-05-10T08:30:00Z",
              "OutputPreferences": {
                "PreferredMonitorName": "DISPLAY2",
                "PreferredMonitorWidth": 1920,
                "PreferredMonitorHeight": 1080,
                "TransitionDurationMs": 500
              },
              "AudioPreferences": {
                "PgmVolume": 0.75,
                "PgmAfv": true,
                "BgmFollowsFtb": true
              },
              "Sources": [
                {
                  "Id": "src-video-1",
                  "Name": "Video Intro",
                  "Kind": "Video",
                  "RelativePath": "media/intro.mp4",
                  "AutoStartOnLive": true,
                  "EndAction": "HoldLastFrame"
                }
              ],
              "BgmTracks": [],
              "DskPresets": []
            }
            """;

        ProjectDocument? doc = JsonSerializer.Deserialize<ProjectDocument>(
            legacyJson,
            ProjectDocument.JsonSerializerOptions);

        Assert.NotNull(doc);
        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal("Assemblea Domenica", doc.ProjectName);
        Assert.Null(doc.ShowCueSheet);
        Assert.Single(doc.Sources);
        Assert.Equal("src-video-1", doc.Sources[0].Id);
        Assert.Equal(ProjectSourceKind.Video, doc.Sources[0].Kind);
        Assert.Equal(MediaEndAction.HoldLastFrame, doc.Sources[0].EndAction);
    }

    [Fact]
    public void ProjectDocument_WithoutShowCueSheet_OmitsShowCueSheetInSerializedJson()
    {
        ProjectDocument doc = new()
        {
            SchemaVersion = 1,
            ProjectName = "Solo Switcher"
        };

        string json = JsonSerializer.Serialize(doc, ProjectDocument.JsonSerializerOptions);

        Assert.DoesNotContain("ShowCueSheet", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ShowCueSheet_FullRoundTrip_PreservesAllCueTypesActionsAndReadableEnums()
    {
        Guid headerId = Guid.NewGuid();
        Guid videoCueId = Guid.NewGuid();
        Guid noteCueId = Guid.NewGuid();

        ProjectDocument original = new()
        {
            SchemaVersion = 2,
            ProjectName = "Congresso 2026",
            ShowCueSheet = new ShowCueSheet
            {
                Name = "Sessione Mattina",
                AutoPreviewNextCue = true,
                GoDebounceMs = 600,
                AllowStandbyNavigationInSafeLock = false,
                Cues =
                [
                    new CueItem
                    {
                        Id = headerId,
                        Number = "",
                        Type = CueItemType.SectionHeader,
                        Title = "APERTURA",
                        ColorHex = "#2E323B"
                    },
                    new CueItem
                    {
                        Id = videoCueId,
                        Number = "1",
                        Type = CueItemType.Standard,
                        Title = "Sigla Video + BGM Duck",
                        OperatorNote = "Verificare livello microfono palco",
                        ColorHex = "#22C55E",
                        EstimatedDurationSec = 95,
                        Video = new CueVideoAction
                        {
                            TargetSourceId = "src-video-intro",
                            Transition = CueTransitionMode.Fade,
                            TransitionDurationMs = 700,
                            MediaStartMode = CueMediaStartMode.PlayFromStart,
                            EndOfMedia = new CueEndOfMediaAction
                            {
                                Behavior = CueEndOfMediaBehavior.AutoFollowNextCue,
                                PreRollOffsetMs = 350
                            }
                        },
                        Dsk = new CueOverlayAction
                        {
                            Mode = CueOverlayMode.Show,
                            SlotId = "dsk-preset-1"
                        },
                        Pip = new CueOverlayAction
                        {
                            Mode = CueOverlayMode.Hide,
                            SlotId = "pip-lis"
                        },
                        Audio = new CueAudioAction
                        {
                            BgmMode = CueBgmMode.Duck,
                            BgmFadeMs = 1200,
                            TargetDuckDb = -18.5
                        },
                        Stage = new CueStageAction
                        {
                            TimerCommand = CueStageTimerCommand.StartCountdown,
                            TimerDurationSec = 300,
                            StageMessage = "Inizio fra 5 minuti"
                        },
                        Trigger = new CueTriggerAction
                        {
                            Mode = CueTriggerMode.AutoAfterDelay,
                            AutoDelayMs = 2500
                        }
                    },
                    new CueItem
                    {
                        Id = noteCueId,
                        Number = "1.5",
                        Type = CueItemType.NoteOnly,
                        Title = "Avviso Regia",
                        OperatorNote = "Solo nota su Stage Monitor",
                        Stage = new CueStageAction
                        {
                            TimerCommand = CueStageTimerCommand.SyncKhTimer,
                            StageMessage = "Prossimo oratore pronto"
                        }
                    }
                ]
            }
        };

        string json = JsonSerializer.Serialize(original, ProjectDocument.JsonSerializerOptions);

        // Enum serializzati come stringhe leggibili e proprietà calcolata IsExecutable esclusa
        Assert.Contains("\"AutoFollowNextCue\"", json, StringComparison.Ordinal);
        Assert.Contains("\"PlayFromStart\"", json, StringComparison.Ordinal);
        Assert.Contains("\"StartCountdown\"", json, StringComparison.Ordinal);
        Assert.Contains("\"SectionHeader\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"IsExecutable\"", json, StringComparison.Ordinal);

        ProjectDocument? restored = JsonSerializer.Deserialize<ProjectDocument>(
            json,
            ProjectDocument.JsonSerializerOptions);

        Assert.NotNull(restored);
        Assert.Equal(2, restored.SchemaVersion);
        Assert.NotNull(restored.ShowCueSheet);
        Assert.Equal("Sessione Mattina", restored.ShowCueSheet.Name);
        Assert.True(restored.ShowCueSheet.AutoPreviewNextCue);
        Assert.Equal(600, restored.ShowCueSheet.GoDebounceMs);
        Assert.False(restored.ShowCueSheet.AllowStandbyNavigationInSafeLock);
        Assert.Equal(3, restored.ShowCueSheet.Cues.Count);

        CueItem restoredHeader = restored.ShowCueSheet.Cues[0];
        Assert.Equal(headerId, restoredHeader.Id);
        Assert.Equal(CueItemType.SectionHeader, restoredHeader.Type);
        Assert.False(restoredHeader.IsExecutable);

        CueItem restoredVideo = restored.ShowCueSheet.Cues[1];
        Assert.Equal(videoCueId, restoredVideo.Id);
        Assert.Equal("1", restoredVideo.Number);
        Assert.True(restoredVideo.IsExecutable);
        Assert.NotNull(restoredVideo.Video);
        Assert.Equal("src-video-intro", restoredVideo.Video.TargetSourceId);
        Assert.Equal(CueTransitionMode.Fade, restoredVideo.Video.Transition);
        Assert.Equal(700, restoredVideo.Video.TransitionDurationMs);
        Assert.Equal(CueMediaStartMode.PlayFromStart, restoredVideo.Video.MediaStartMode);
        Assert.NotNull(restoredVideo.Video.EndOfMedia);
        Assert.Equal(CueEndOfMediaBehavior.AutoFollowNextCue, restoredVideo.Video.EndOfMedia.Behavior);
        Assert.Equal(350, restoredVideo.Video.EndOfMedia.PreRollOffsetMs);

        Assert.NotNull(restoredVideo.Dsk);
        Assert.Equal(CueOverlayMode.Show, restoredVideo.Dsk.Mode);
        Assert.Equal("dsk-preset-1", restoredVideo.Dsk.SlotId);

        Assert.NotNull(restoredVideo.Pip);
        Assert.Equal(CueOverlayMode.Hide, restoredVideo.Pip.Mode);
        Assert.Equal("pip-lis", restoredVideo.Pip.SlotId);

        Assert.NotNull(restoredVideo.Audio);
        Assert.Equal(CueBgmMode.Duck, restoredVideo.Audio.BgmMode);
        Assert.Equal(1200, restoredVideo.Audio.BgmFadeMs);
        Assert.Equal(-18.5, restoredVideo.Audio.TargetDuckDb);

        Assert.NotNull(restoredVideo.Stage);
        Assert.Equal(CueStageTimerCommand.StartCountdown, restoredVideo.Stage.TimerCommand);
        Assert.Equal(300, restoredVideo.Stage.TimerDurationSec);
        Assert.Equal("Inizio fra 5 minuti", restoredVideo.Stage.StageMessage);

        Assert.NotNull(restoredVideo.Trigger);
        Assert.Equal(CueTriggerMode.AutoAfterDelay, restoredVideo.Trigger.Mode);
        Assert.Equal(2500, restoredVideo.Trigger.AutoDelayMs);

        CueItem restoredNote = restored.ShowCueSheet.Cues[2];
        Assert.Equal(noteCueId, restoredNote.Id);
        Assert.Equal(CueItemType.NoteOnly, restoredNote.Type);
        Assert.True(restoredNote.IsExecutable);
        Assert.Null(restoredNote.Video);
        Assert.Equal(CueStageTimerCommand.SyncKhTimer, restoredNote.Stage?.TimerCommand);
    }

    [Fact]
    public void Deserialization_AcceptsCaseInsensitiveKeysAndEnums_AndClampsSafetyRanges()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "projectName": "Test Case Insensitive",
              "showCueSheet": {
                "name": "Scaletta Test",
                "goDebounceMs": 99999,
                "cues": [
                  {
                    "number": "1",
                    "type": "standard",
                    "title": "Cue Clamp",
                    "video": {
                      "targetSourceId": "cam-1",
                      "transition": "cut",
                      "mediaStartMode": "resume",
                      "endOfMedia": {
                        "behavior": "autoFollowNextCue",
                        "preRollOffsetMs": -150
                      }
                    },
                    "trigger": {
                      "mode": "autoAfterDelay",
                      "autoDelayMs": -50
                    }
                  }
                ]
              }
            }
            """;

        ProjectDocument? doc = JsonSerializer.Deserialize<ProjectDocument>(
            json,
            ProjectDocument.JsonSerializerOptions);

        Assert.NotNull(doc?.ShowCueSheet);
        doc.ShowCueSheet.Normalize();

        Assert.Equal(ShowCueSheet.MaxGoDebounceMs, doc.ShowCueSheet.GoDebounceMs);
        CueItem cue = Assert.Single(doc.ShowCueSheet.Cues);
        Assert.Equal(CueItemType.Standard, cue.Type);
        Assert.Equal(CueTransitionMode.Cut, cue.Video?.Transition);
        Assert.Equal(CueMediaStartMode.Resume, cue.Video?.MediaStartMode);
        Assert.Equal(CueEndOfMediaBehavior.AutoFollowNextCue, cue.Video?.EndOfMedia?.Behavior);
        Assert.Equal(0, cue.Video?.EndOfMedia?.PreRollOffsetMs);
        Assert.Equal(CueTriggerMode.AutoAfterDelay, cue.Trigger?.Mode);
        Assert.Equal(0, cue.Trigger?.AutoDelayMs);
    }
}
