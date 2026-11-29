using Application.Orders;
using Domain.Entities;
using Domain.Enums;
using FluentAssertions;
using Infrastructure.Services;
using Xunit;

namespace DigitalDarzi.UnitTests.Orders;

public class ProductionStageCatalogueTests
{
    private static ProductionStageOption Row(int code, string name, int phase, bool hidden = false, int sort = 0, bool deleted = false)
        => new() { Code = code, Name = name, Phase = phase, IsHidden = hidden, SortOrder = sort, IsDeleted = deleted };

    // Rule: a shop that never touched its stages still gets the six built-in ones.
    // Why:  existing branches have no rows; assigning, the board and karigar rates must keep working.
    [Fact]
    public void FromRows_NoRows_ReturnsTheSixBuiltInStagesInOrder()
    {
        var catalogue = ProductionStageCatalogue.FromRows(Array.Empty<ProductionStageOption>());

        catalogue.All.Select(s => s.Code).Should().Equal(1, 2, 3, 4, 5, 6);
        catalogue.All.Should().OnlyContain(s => s.IsBuiltIn && !s.IsHidden && s.Phase == s.Code);
        catalogue.NameOf(ProductionStage.QualityCheck).Should().Be("Quality check");
    }

    // Rule: a rename only changes the label; the built-in keeps its code and phase.
    [Fact]
    public void FromRows_RenamedBuiltIn_UsesShopNameAndKeepsPhase()
    {
        var catalogue = ProductionStageCatalogue.FromRows(new[] { Row(5, "Kaaj Button", phase: 2, sort: 50) });

        catalogue.NameOf(5).Should().Be("Kaaj Button");
        catalogue.PhaseOf(5).Should().Be(ProductionStage.Finishing);
        catalogue.All.Single(s => s.Code == 5).DefaultName.Should().Be("Finishing");
    }

    // Rule: a shop's own stage moves the order like the built-in stage it works like.
    // Why:  "Press" with phase Finishing must advance the order to Finishing when started.
    [Fact]
    public void PhaseOf_CustomStage_MapsToItsPhaseForStatusMoves()
    {
        var catalogue = ProductionStageCatalogue.FromRows(new[] { Row(100, "Press", phase: (int)ProductionStage.Finishing, sort: 70) });

        var phase = catalogue.PhaseOf(100);

        phase.Should().Be(ProductionStage.Finishing);
        OrderStateMachine.ShouldAutoAdvance(OrderStatus.Stitching, phase!.Value, out var target).Should().BeTrue();
        target.Should().Be(OrderStatus.Finishing);
    }

    // Rule: an unknown or deleted code never moves the order.
    [Fact]
    public void PhaseOf_UnknownOrDeletedCode_ReturnsNull()
    {
        var catalogue = ProductionStageCatalogue.FromRows(new[] { Row(101, "Packing", phase: 5, deleted: true) });

        catalogue.PhaseOf(101).Should().BeNull();
        catalogue.PhaseOf(250).Should().BeNull();
    }

    // Rule: a stored phase that is not a built-in stage falls back to Finishing rather than failing.
    [Fact]
    public void FromRows_CustomStageWithInvalidPhase_FallsBackToFinishing()
        => ProductionStageCatalogue.FromRows(new[] { Row(100, "Press", phase: 42) }).PhaseOf(100)
            .Should().Be(ProductionStage.Finishing);

    // Rule: new work may not use a hidden stage, but work already planned on it carries on.
    [Fact]
    public void CheckUsable_HiddenStage_RefusedForNewWorkAllowedForExisting()
    {
        var catalogue = ProductionStageCatalogue.FromRows(new[] { Row(3, "Embroidery", phase: 3, hidden: true, sort: 30) });

        catalogue.CheckUsable(ProductionStage.Embroidery).Should().Contain("hidden");
        catalogue.CheckUsable(ProductionStage.Embroidery, allowHidden: true).Should().BeNull();
    }

    [Fact]
    public void CheckUsable_UnknownCode_ReturnsReason()
        => ProductionStageCatalogue.FromRows(Array.Empty<ProductionStageOption>()).CheckUsable(150, allowHidden: true)
            .Should().Contain("does not exist");

    [Fact]
    public void NameOf_UnknownCode_FallsBackWithoutThrowing()
        => ProductionStageCatalogue.FromRows(Array.Empty<ProductionStageOption>()).NameOf(150).Should().Be("Stage");

    // Rule: display order follows the shop's sort order, custom stages included.
    [Fact]
    public void All_OrderedBySortOrderThenCode()
    {
        var catalogue = ProductionStageCatalogue.FromRows(new[] { Row(100, "Press", phase: 5, sort: 15) });

        catalogue.All.Select(s => s.Code).Take(3).Should().Equal(1, 100, 2);
    }
}
