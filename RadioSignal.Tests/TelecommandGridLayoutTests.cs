using System.Linq;
using RadioSignalUI.Models;
using RadioSignalUI.Services;
using Xunit;

namespace RadioSignal.Tests;

public class TelecommandGridLayoutTests
{
    private readonly TelecommandStudioService _service;

    public TelecommandGridLayoutTests()
    {
        _service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92));
    }

    [Fact]
    public void DropOnCanvasSlot_PlacesButtonAtExactCoordinates()
    {
        _service.ClearRemoteButtons();

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ButtonPrimitive,
            Title = "Test Button"
        };

        _service.DropOnCanvasSlot(3, 2);

        var btn = _service.ActiveRemote.Buttons.FirstOrDefault();
        Assert.NotNull(btn);
        Assert.Equal(3, btn.GridX);
        Assert.Equal(2, btn.GridY);
        Assert.Equal(1, btn.Width);
        Assert.Equal(1, btn.Height);
    }

    [Fact]
    public void DropOnGroupSlot_PlacesButtonInsideGroupAtCoordinates()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Test Group",
            GridX = 1,
            GridY = 1,
            Width = 4,
            Height = 2,
            Columns = 4
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ButtonPrimitive,
            Title = "Child Button"
        };

        _service.DropOnGroupSlot(group, 2, 1);

        var childBtn = group.Buttons.FirstOrDefault();
        Assert.NotNull(childBtn);
        Assert.Equal(2, childBtn.GridX);
        Assert.Equal(1, childBtn.GridY);
        Assert.Empty(_service.ActiveRemote.Buttons);
    }

    [Fact]
    public void DropCanvasButton_ToGroupSlot_TransfersParentAndAssignsSlot()
    {
        _service.ClearRemoteButtons();

        var canvasBtn = new VirtualRemoteButton
        {
            Label = "Movable Button",
            GridX = 1,
            GridY = 1
        };
        _service.AddButtonToActiveRemote(canvasBtn);

        var group = new VirtualRemoteGroup
        {
            Name = "Target Group",
            GridX = 2,
            GridY = 1,
            Width = 4,
            Height = 2,
            Columns = 4
        };
        _service.AddGroupToActiveRemote(group);

        // Drag canvas button into group at (3, 1)
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasButton,
            Title = canvasBtn.Label,
            SourceButton = canvasBtn,
            SourceGroupId = null
        };

        _service.DropOnGroupSlot(group, 3, 1);

        Assert.Empty(_service.ActiveRemote.Buttons);
        Assert.Single(group.Buttons);
        Assert.Equal("Movable Button", group.Buttons[0].Label);
        Assert.Equal(3, group.Buttons[0].GridX);
        Assert.Equal(1, group.Buttons[0].GridY);
    }

    [Fact]
    public void DropGroup_IntoGroup_IsRejected()
    {
        _service.ClearRemoteButtons();

        var group1 = new VirtualRemoteGroup { Name = "Group 1", GridX = 1, GridY = 1, Width = 3, Height = 2 };
        var group2 = new VirtualRemoteGroup { Name = "Group 2", GridX = 4, GridY = 1, Width = 3, Height = 2 };
        _service.AddGroupToActiveRemote(group1);
        _service.AddGroupToActiveRemote(group2);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = group2.Name,
            SourceGroup = group2
        };

        _service.DropOnGroupSlot(group1, 1, 1);

        // Group 2 should NOT be in Group 1's buttons and both groups should still be distinct on canvas
        Assert.Empty(group1.Buttons);
        Assert.Equal(2, _service.ActiveRemote.Groups.Count);
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void Collision_SwapsOccupyingCanvasButtons()
    {
        _service.ClearRemoteButtons();

        var btn1 = new VirtualRemoteButton
        {
            Label = "Button 1",
            GridX = 1,
            GridY = 1
        };
        var btn2 = new VirtualRemoteButton
        {
            Label = "Button 2",
            GridX = 2,
            GridY = 1
        };
        _service.AddButtonToActiveRemote(btn1);
        _service.AddButtonToActiveRemote(btn2);

        // Drag Button 1 onto Slot (2, 1) where Button 2 is located
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasButton,
            Title = btn1.Label,
            SourceButton = btn1,
            SourceGroupId = null
        };

        _service.DropOnCanvasSlot(2, 1);

        // Button 1 should now be at (2, 1) and Button 2 should have swapped to (1, 1)
        Assert.Equal(2, btn1.GridX);
        Assert.Equal(1, btn1.GridY);
        Assert.Equal(1, btn2.GridX);
        Assert.Equal(1, btn2.GridY);
    }

    [Fact]
    public void ResizeButton_ClampsToMaxColumns()
    {
        var btn = new VirtualRemoteButton
        {
            GridX = 5,
            GridY = 1,
            Width = 1,
            Height = 1
        };

        // On a 6-column grid with GridX = 5, maximum Width is 6 - 5 + 1 = 2
        _service.ResizeButton(btn, 4, 2, maxCols: 6);

        Assert.Equal(2, btn.Width);
        Assert.Equal(2, btn.Height);
    }

    [Fact]
    public void ResizeGroup_ClampsToMaxColumns()
    {
        var group = new VirtualRemoteGroup
        {
            GridX = 4,
            GridY = 1,
            Width = 2,
            Height = 2
        };

        // On a 6-column grid with GridX = 4, maximum Width is 6 - 4 + 1 = 3
        _service.ResizeGroup(group, 5, 3, maxCols: 6);

        Assert.Equal(3, group.Width);
        Assert.Equal(3, group.Height);
    }

    [Fact]
    public void EnsureGridLayout_AssignsCoordinatesToLegacyRemote()
    {
        var legacyRemote = new VirtualRemote
        {
            Name = "Legacy Remote",
            CanvasColumns = 6,
            Buttons = new()
            {
                new VirtualRemoteButton { Label = "B1", GridX = 0, GridY = 0 },
                new VirtualRemoteButton { Label = "B2", GridX = 0, GridY = 0 },
                new VirtualRemoteButton { Label = "B3", GridX = 0, GridY = 0 }
            },
            Groups = new()
            {
                new VirtualRemoteGroup
                {
                    Name = "G1",
                    GridX = 0,
                    GridY = 0,
                    Width = 4,
                    Height = 2,
                    Columns = 4,
                    Buttons = new()
                    {
                        new VirtualRemoteButton { Label = "GB1", GridX = 0, GridY = 0 },
                        new VirtualRemoteButton { Label = "GB2", GridX = 0, GridY = 0 }
                    }
                }
            }
        };

        _service.EnsureGridLayout(legacyRemote);

        // Group G1 should have valid positive coordinates
        var g1 = legacyRemote.Groups[0];
        Assert.True(g1.GridX > 0);
        Assert.True(g1.GridY > 0);

        // Group buttons should have valid internal positive coordinates
        Assert.True(g1.Buttons[0].GridX > 0);
        Assert.True(g1.Buttons[0].GridY > 0);
        Assert.True(g1.Buttons[1].GridX > 0);
        Assert.True(g1.Buttons[1].GridY > 0);

        // Standalone buttons should have valid positive coordinates on canvas
        foreach (var b in legacyRemote.Buttons)
        {
            Assert.True(b.GridX > 0);
            Assert.True(b.GridY > 0);
        }
    }

    [Fact]
    public void ExportAndImport_PreservesGridCoordinates()
    {
        var remote = new VirtualRemote
        {
            Name = "Grid Test Remote",
            CanvasColumns = 8,
            ShowGridGuides = true,
            Buttons = new()
            {
                new VirtualRemoteButton { Label = "CustomBtn", GridX = 3, GridY = 2, Width = 2, Height = 1 }
            },
            Groups = new()
            {
                new VirtualRemoteGroup
                {
                    Name = "CustomGrp",
                    GridX = 1,
                    GridY = 1,
                    Width = 4,
                    Height = 2,
                    Columns = 4,
                    Buttons = new()
                    {
                        new VirtualRemoteButton { Label = "GrpChild", GridX = 2, GridY = 2, Width = 1, Height = 1 }
                    }
                }
            }
        };

        string json = _service.ExportRemoteToJson(remote);
        var imported = _service.ImportRemoteFromJson(json);

        Assert.NotNull(imported);
        Assert.Equal(8, imported.CanvasColumns);
        Assert.True(imported.ShowGridGuides);

        var importedBtn = imported.Buttons.FirstOrDefault(b => b.Label == "CustomBtn");
        Assert.NotNull(importedBtn);
        Assert.Equal(3, importedBtn.GridX);
        Assert.Equal(2, importedBtn.GridY);
        Assert.Equal(2, importedBtn.Width);
        Assert.Equal(1, importedBtn.Height);

        var importedGrp = imported.Groups.FirstOrDefault(g => g.Name == "CustomGrp");
        Assert.NotNull(importedGrp);
        Assert.Equal(1, importedGrp.GridX);
        Assert.Equal(1, importedGrp.GridY);
        Assert.Equal(4, importedGrp.Width);
        Assert.Equal(2, importedGrp.Height);
        Assert.Equal(4, importedGrp.Columns);

        var importedChild = importedGrp.Buttons.FirstOrDefault(b => b.Label == "GrpChild");
        Assert.NotNull(importedChild);
        Assert.Equal(2, importedChild.GridX);
        Assert.Equal(2, importedChild.GridY);
    }

    [Fact]
    public void CompactCanvasGrid_CollapsesEmptyRows()
    {
        _service.ClearRemoteButtons();

        // Button at row 1 and Button at row 4 (rows 2 and 3 are empty)
        var btn1 = new VirtualRemoteButton { Label = "B1", GridX = 1, GridY = 1, Height = 1 };
        var btn2 = new VirtualRemoteButton { Label = "B2", GridX = 1, GridY = 4, Height = 1 };

        _service.AddButtonToActiveRemote(btn1);
        _service.AddButtonToActiveRemote(btn2);

        _service.CompactCanvasGrid();

        // Btn1 should stay at row 1, Btn2 should have shifted up to row 2
        Assert.Equal(1, btn1.GridY);
        Assert.Equal(2, btn2.GridY);
    }

    [Fact]
    public void CompactGroupGrid_CollapsesEmptyRowsInsideGroup()
    {
        var group = new VirtualRemoteGroup
        {
            Name = "Group with Gaps",
            GridX = 1,
            GridY = 1,
            Width = 4,
            Height = 3,
            Columns = 4
        };

        var btn1 = new VirtualRemoteButton { Label = "GB1", GridX = 1, GridY = 1, Height = 1 };
        var btn2 = new VirtualRemoteButton { Label = "GB2", GridX = 1, GridY = 3, Height = 1 }; // Row 2 empty
        group.Buttons.Add(btn1);
        group.Buttons.Add(btn2);

        _service.CompactGroupGrid(group);

        Assert.Equal(1, btn1.GridY);
        Assert.Equal(2, btn2.GridY);
    }

    [Fact]
    public void DropOnCanvasSlot_WithResizeButton_ResizesButtonToCoverSlots()
    {
        _service.ClearRemoteButtons();

        var btn = new VirtualRemoteButton { Label = "Resizable Button", GridX = 2, GridY = 1, Width = 1, Height = 1 };
        _service.AddButtonToActiveRemote(btn);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeButton,
            SourceButton = btn
        };

        // User dragged corner from (2, 1) down to (4, 3)
        _service.DropOnCanvasSlot(4, 3);

        Assert.Equal(2, btn.GridX);
        Assert.Equal(1, btn.GridY);
        Assert.Equal(3, btn.Width); // Cols 2, 3, 4 -> width 3
        Assert.Equal(3, btn.Height); // Rows 1, 2, 3 -> height 3
    }

    [Fact]
    public void DropOnCanvasSlot_WithResizeGroup_ResizesGroupToCoverSlots()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Resizable Group",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 1,
            Columns = 4
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeGroup,
            SourceGroup = group
        };

        // User dragged corner down to (4, 2)
        _service.DropOnCanvasSlot(4, 2);

        Assert.Equal(1, group.GridX);
        Assert.Equal(1, group.GridY);
        Assert.Equal(4, group.Width);
        Assert.Equal(2, group.Height);
    }

    [Fact]
    public void DropOnGroupSlot_WithResizeButton_ResizesButtonInsideGroup()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Container Group",
            GridX = 1,
            GridY = 1,
            Width = 4,
            Height = 2,
            Columns = 4
        };
        var btn = new VirtualRemoteButton { Label = "Group Child", GridX = 1, GridY = 1, Width = 1, Height = 1 };
        group.Buttons.Add(btn);
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeButton,
            SourceButton = btn,
            SourceGroupId = group.Id
        };

        // User dragged corner to (2, 2) inside the group
        _service.DropOnGroupSlot(group, 2, 2);

        Assert.Equal(1, btn.GridX);
        Assert.Equal(1, btn.GridY);
        Assert.Equal(2, btn.Width);
        Assert.Equal(2, btn.Height);
    }
}
