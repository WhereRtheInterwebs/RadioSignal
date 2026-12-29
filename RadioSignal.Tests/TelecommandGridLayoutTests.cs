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
        _service = new TelecommandStudioService(new RadioSignal.RadioPipeline(433.92, () => null));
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

    [Fact]
    public void Group_OneToOne_CanvasAndInternalGridDimensions_Match()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "1:1 Grid Group",
            GridX = 1,
            GridY = 1,
            Width = 3,
            Height = 2
        };
        _service.AddGroupToActiveRemote(group);

        // Group internal columns should match its canvas width
        Assert.Equal(3, group.Width);
        Assert.Equal(2, group.Height);

        // Resizing group on canvas to 2x3 should update width, height, and columns 1:1
        _service.ResizeGroup(group, 2, 3, _service.ActiveRemote.CanvasColumns);
        Assert.Equal(2, group.Width);
        Assert.Equal(3, group.Height);
        Assert.Equal(2, group.Columns);

        // Fill the 2x3 group with 6 buttons
        for (int r = 1; r <= 3; r++)
        {
            for (int c = 1; c <= 2; c++)
            {
                group.Buttons.Add(new VirtualRemoteButton { Label = $"B_{c}_{r}", GridX = c, GridY = r, Width = 1, Height = 1 });
            }
        }

        // When group is full, FindNextAvailableGroupSlot should auto-expand group height to 4
        var nextSlot = _service.FindNextAvailableGroupSlot(group, 1, 1);
        Assert.Equal(1, nextSlot.X);
        Assert.Equal(4, nextSlot.Y);
        Assert.Equal(4, group.Height); // Height expanded to 4 on canvas!
    }

    [Fact]
    public void DropOnCanvasSlot_WithResizeGroup_CanShrinkTo1ColumnWide()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Shrinkable Group",
            GridX = 3,
            GridY = 2,
            Width = 3,
            Height = 2,
            Columns = 3
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeGroup,
            SourceGroup = group
        };

        // User dragged resize handle inward to canvas slot (3, 2) which is the top-left of the group
        _service.DropOnCanvasSlot(3, 2);

        Assert.Equal(3, group.GridX);
        Assert.Equal(2, group.GridY);
        Assert.Equal(1, group.Width); // Successfully shrunk to 1 column wide!
        Assert.Equal(1, group.Height); // Successfully shrunk to 1 row tall!
        Assert.Equal(1, group.Columns); // Internal columns stay 1:1 with width
    }

    [Fact]
    public void DropOnGroupSlot_WithResizeGroup_CanShrinkGroupViaInternalSlot()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Internal Shrink Group",
            GridX = 1,
            GridY = 1,
            Width = 4,
            Height = 3,
            Columns = 4
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeGroup,
            SourceGroup = group
        };

        // Dropping on internal group slot (1, 2) inside the group
        _service.DropOnGroupSlot(group, 1, 2);

        Assert.Equal(1, group.Width); // Shrunk to 1 column wide!
        Assert.Equal(2, group.Height);
        Assert.Equal(1, group.Columns);
    }

    [Fact]
    public void ResizeGroup_To1ColumnWide_ClampsChildButtons()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Group With Wide Button",
            GridX = 1,
            GridY = 1,
            Width = 3,
            Height = 2,
            Columns = 3,
            Buttons = new()
            {
                new VirtualRemoteButton { Label = "Wide Child", GridX = 2, GridY = 1, Width = 2, Height = 1 }
            }
        };
        _service.AddGroupToActiveRemote(group);

        _service.ResizeGroup(group, 1, 1, _service.ActiveRemote.CanvasColumns);

        Assert.Equal(1, group.Width);
        Assert.Equal(1, group.Height);
        Assert.Equal(1, group.Columns);

        var child = group.Buttons[0];
        Assert.Equal(1, child.GridX);
        Assert.Equal(1, child.Width);
        Assert.Equal(1, child.Height);
    }

    [Fact]
    public void DropOnCanvas_WithResizePayload_CancelsWithoutMoving()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Group Test",
            GridX = 2,
            GridY = 1,
            Width = 3,
            Height = 2
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeGroup,
            SourceGroup = group
        };

        _service.DropOnCanvas();

        Assert.Null(_service.ActiveDragPayload);
        Assert.Equal(2, group.GridX);
        Assert.Equal(1, group.GridY);
        Assert.Equal(3, group.Width);
        Assert.Equal(2, group.Height);
    }

    [Fact]
    public void Group_CanBe1RowTall_OnCreationAndResize()
    {
        _service.ClearRemoteButtons();

        // 1. Primitive drop creates 1 row tall group
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ButtonGroupPrimitive
        };
        _service.DropOnCanvasSlot(1, 1);

        var group = Assert.Single(_service.ActiveRemote.Groups);
        Assert.Equal(1, group.Height);

        // 2. Resizing group allows 1 row tall
        _service.ResizeGroup(group, 3, 1, _service.ActiveRemote.CanvasColumns);
        Assert.Equal(1, group.Height);
        Assert.Equal(3, group.Width);
    }

    [Fact]
    public void DragGroup_OverItself_MovesToNewPosition()
    {
        _service.ClearRemoteButtons();

        // 2x2 group at (1, 1)
        var group = new VirtualRemoteGroup
        {
            Name = "Movable Group",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(group);

        // Drag group down 1 row to slot (1, 2) which overlaps with its old footprint
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = group.Name,
            SourceGroup = group,
            SourceGroupId = group.Id
        };

        _service.DropOnCanvasSlot(1, 2);

        Assert.Equal(1, group.GridX);
        Assert.Equal(2, group.GridY); // Successfully shifted down 1 row!
        Assert.Equal(2, group.Width);
        Assert.Equal(2, group.Height);
    }

    [Fact]
    public void DropGroup_OntoItself_DoesNotTriggerForbiddenError()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Self Drop Group",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = group.Name,
            SourceGroup = group,
            SourceGroupId = group.Id
        };

        // Dropping on itself in DropOnGroupSlot
        _service.DropOnGroupSlot(group, 1, 1);

        // Should not fail or crash, payload should be cleared
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void RemoveGroup_WithKeepButtons_PreservesCanvasCoordinatesRelativeToGroup()
    {
        _service.ClearRemoteButtons();

        // Group at canvas (3, 2)
        var group = new VirtualRemoteGroup
        {
            Name = "Group to Ungroup",
            GridX = 3,
            GridY = 2,
            Width = 3,
            Height = 2,
            Buttons = new()
            {
                new VirtualRemoteButton { Label = "TopLeftChild", GridX = 1, GridY = 1, Width = 1, Height = 1 },
                new VirtualRemoteButton { Label = "BottomRightChild", GridX = 2, GridY = 2, Width = 1, Height = 1 }
            }
        };
        _service.AddGroupToActiveRemote(group);

        // Ungroup buttons
        _service.RemoveGroupFromActiveRemote(group, keepButtons: true);

        Assert.Empty(_service.ActiveRemote.Groups);
        Assert.Equal(2, _service.ActiveRemote.Buttons.Count);

        var btn1 = _service.ActiveRemote.Buttons.First(b => b.Label == "TopLeftChild");
        Assert.Equal(3, btn1.GridX); // 3 + 1 - 1 = 3
        Assert.Equal(2, btn1.GridY); // 2 + 1 - 1 = 2

        var btn2 = _service.ActiveRemote.Buttons.First(b => b.Label == "BottomRightChild");
        Assert.Equal(4, btn2.GridX); // 3 + 2 - 1 = 4
        Assert.Equal(3, btn2.GridY); // 2 + 2 - 1 = 3
    }

    [Fact]
    public void SetCanvasColumns_RangeClampedBetween1And12()
    {
        _service.SetCanvasColumns(1);
        Assert.Equal(1, _service.ActiveRemote.CanvasColumns);

        _service.SetCanvasColumns(12);
        Assert.Equal(12, _service.ActiveRemote.CanvasColumns);

        _service.SetCanvasColumns(0);
        Assert.Equal(1, _service.ActiveRemote.CanvasColumns);

        _service.SetCanvasColumns(15);
        Assert.Equal(12, _service.ActiveRemote.CanvasColumns);

        _service.SetCanvasColumns(5);
        Assert.Equal(5, _service.ActiveRemote.CanvasColumns);
    }

    [Fact]
    public void DropGroup_OntoItselfInGroupSlot_MovesGroupToCalculatedCanvasPosition()
    {
        _service.ClearRemoteButtons();

        var group = new VirtualRemoteGroup
        {
            Name = "Self Drag Group",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = group.Name,
            SourceGroup = group
        };

        // Drag down 1 row by dropping on internal slot (1, 2)
        _service.DropOnGroupSlot(group, 1, 2);

        Assert.Equal(1, group.GridX);
        Assert.Equal(2, group.GridY);
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void DropGroup_OntoItselfChildButton_MovesGroupToCalculatedCanvasPosition()
    {
        _service.ClearRemoteButtons();

        var childBtn = new VirtualRemoteButton
        {
            Label = "Child",
            GridX = 2,
            GridY = 1,
            Width = 1,
            Height = 1
        };

        var group = new VirtualRemoteGroup
        {
            Name = "Self Drag Group 2",
            GridX = 2,
            GridY = 2,
            Width = 3,
            Height = 2,
            Buttons = new List<VirtualRemoteButton> { childBtn }
        };
        _service.AddGroupToActiveRemote(group);

        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = group.Name,
            SourceGroup = group
        };

        // Drop on child button at relative slot (2, 1) -> canvas (2 + 2 - 1, 2 + 1 - 1) = (3, 2)
        _service.DropOnButton(childBtn, 0, group.Id);

        Assert.Equal(3, group.GridX);
        Assert.Equal(2, group.GridY);
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void DoesFootprintIntersectOtherGroup_DetectsCollisionsAccurately()
    {
        _service.ClearRemoteButtons();

        // Group 1 at (3, 1), 2 cols wide by 2 rows tall (occupies X: 3..4, Y: 1..2)
        var g1 = new VirtualRemoteGroup
        {
            Id = "g1",
            Name = "Existing Group",
            GridX = 3,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(g1);

        // 1. Partial horizontal overlap: footprint at X: 2..3, Y: 1 (overlaps at X:3)
        Assert.True(_service.DoesFootprintIntersectOtherGroup(targetX: 2, targetY: 1, width: 2, height: 1, excludeGroupId: null));

        // 2. Partial vertical overlap: footprint at X: 3, Y: 2..3 (overlaps at Y:2)
        Assert.True(_service.DoesFootprintIntersectOtherGroup(targetX: 3, targetY: 2, width: 1, height: 2, excludeGroupId: null));

        // 3. Fully inside: footprint at X: 3, Y: 1
        Assert.True(_service.DoesFootprintIntersectOtherGroup(targetX: 3, targetY: 1, width: 1, height: 1, excludeGroupId: null));

        // 4. Complete enclosure: footprint at X: 2..5, Y: 1..3
        Assert.True(_service.DoesFootprintIntersectOtherGroup(targetX: 2, targetY: 1, width: 4, height: 3, excludeGroupId: null));

        // 5. Adjacent to the left (X: 1..2, Y: 1) -> NO overlap
        Assert.False(_service.DoesFootprintIntersectOtherGroup(targetX: 1, targetY: 1, width: 2, height: 1, excludeGroupId: null));

        // 6. Adjacent below (X: 3..4, Y: 3) -> NO overlap
        Assert.False(_service.DoesFootprintIntersectOtherGroup(targetX: 3, targetY: 3, width: 2, height: 1, excludeGroupId: null));

        // 7. Same group excluded (self-drag) -> NO overlap
        Assert.False(_service.DoesFootprintIntersectOtherGroup(targetX: 3, targetY: 1, width: 2, height: 2, excludeGroupId: "g1"));
    }

    [Fact]
    public void DropOnCanvasSlot_BlocksGroupIntersection_WhenFootprintOverlapsAnotherGroup()
    {
        _service.ClearRemoteButtons();

        // Group A at (1, 1), size 2x2
        var groupA = new VirtualRemoteGroup
        {
            Id = "grpA",
            Name = "Group A",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        // Group B at (4, 1), size 2x2
        var groupB = new VirtualRemoteGroup
        {
            Id = "grpB",
            Name = "Group B",
            GridX = 4,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(groupA);
        _service.AddGroupToActiveRemote(groupB);

        // Attempt to drag Group A to slot (3, 1), which would occupy X: 3..4, Y: 1..2 (intersecting Group B at col 4)
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.CanvasGroup,
            Title = groupA.Name,
            SourceGroup = groupA
        };

        _service.DropOnCanvasSlot(3, 1);

        // Group A should NOT move; it must remain at (1, 1)
        Assert.Equal(1, groupA.GridX);
        Assert.Equal(1, groupA.GridY);
        // Group B must remain at (4, 1)
        Assert.Equal(4, groupB.GridX);
        Assert.Equal(1, groupB.GridY);
        // Drag payload cleared
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void DropOnCanvasSlot_BlocksButtonGroupPrimitive_WhenFootprintOverlapsExistingGroup()
    {
        _service.ClearRemoteButtons();

        // Group at (3, 1), size 2x2
        var existingGroup = new VirtualRemoteGroup
        {
            Name = "Existing",
            GridX = 3,
            GridY = 1,
            Width = 2,
            Height = 2
        };
        _service.AddGroupToActiveRemote(existingGroup);

        // Primitive button group has width 4 (clamped to canvas width), dropped at (1, 1) -> covers X: 1..4 (intersects at 3 and 4)
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ButtonGroupPrimitive,
            Title = "New Button Group"
        };

        _service.DropOnCanvasSlot(1, 1);

        // Should NOT create the group; only the existing group should remain
        Assert.Single(_service.ActiveRemote.Groups);
        Assert.Equal("Existing", _service.ActiveRemote.Groups[0].Name);
        Assert.Null(_service.ActiveDragPayload);
    }

    [Fact]
    public void DropOnCanvasSlot_BlocksResizeGroup_WhenExpandedFootprintOverlapsAnotherGroup()
    {
        _service.ClearRemoteButtons();

        // Group 1 at (1, 1), size 2x1
        var group1 = new VirtualRemoteGroup
        {
            Id = "g1",
            Name = "Group 1",
            GridX = 1,
            GridY = 1,
            Width = 2,
            Height = 1
        };
        // Group 2 at (4, 1), size 2x1
        var group2 = new VirtualRemoteGroup
        {
            Id = "g2",
            Name = "Group 2",
            GridX = 4,
            GridY = 1,
            Width = 2,
            Height = 1
        };
        _service.AddGroupToActiveRemote(group1);
        _service.AddGroupToActiveRemote(group2);

        // Attempt to resize Group 1 from width 2 to width 4 by dragging resize handle to slot (4, 1)
        _service.ActiveDragPayload = new DragTransferPayload
        {
            ItemType = DragItemType.ResizeGroup,
            Title = group1.Name,
            SourceGroup = group1
        };

        _service.DropOnCanvasSlot(4, 1);

        // Group 1 must NOT be resized to overlap Group 2; width remains 2
        Assert.Equal(2, group1.Width);
        Assert.Null(_service.ActiveDragPayload);
    }
}
