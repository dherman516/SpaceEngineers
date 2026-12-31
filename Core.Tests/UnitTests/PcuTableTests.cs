using FluentAssertions;
using Xunit;
using static SE2SaveEditor.Core.PcuTable;

namespace Core.Tests.UnitTests
{
    public class PcuTableTests
    {
        [Fact]
        public void ResolveDebrisThreshold_Default_Returns10()
        {
            // Act
            var result = ResolveDebrisThreshold(null);

            // Assert
            result.Should().Be(DefaultDebrisThreshold);
            result.Should().Be(10);
        }

        [Fact]
        public void ResolveDebrisThreshold_ExplicitValue_ReturnsThatValue()
        {
            // Arrange
            int? requested = 5;

            // Act
            var result = ResolveDebrisThreshold(requested);

            // Assert
            result.Should().Be(5);
        }

        [Fact]
        public void IsValidDebrisPcu_ValidRange_1To99_ReturnsTrue()
        {
            // Arrange & Act
            bool v1 = IsValidDebrisPcu(1);
            bool v2 = IsValidDebrisPcu(99);

            // Assert
            v1.Should().BeTrue();
            v2.Should().BeTrue();
        }

        [Fact]
        public void IsValidDebrisPcu_Zero_ReturnsFalse()
        {
            // Act & Assert
            IsValidDebrisPcu(0).Should().BeFalse();
        }

        [Fact]
        public void IsValidDebrisPcu_Negative_ReturnsFalse()
        {
            // Act & Assert
            IsValidDebrisPcu(-5).Should().BeFalse();
        }

        [Fact]
        public void IsValidDebrisPcu_AtCap_ReturnsFalse()
        {
            // Act & Assert
            IsValidDebrisPcu(100).Should().BeFalse();
        }

        [Fact]
        public void IsValidDebrisPcu_AboveCap_ReturnsFalse()
        {
            // Act & Assert
            IsValidDebrisPcu(150).Should().BeFalse();
        }

        [Fact]
        public void EstimatePcu_OneBlock_Returns1()
        {
            // Act
            var result = EstimatePcu(1);

            // Assert
            result.Should().Be(1);
        }

        [Fact]
        public void EstimatePcu_FiftyBlocks_Returns50()
        {
            // Act
            var result = EstimatePcu(50);

            // Assert
            result.Should().Be(50);
        }

        [Fact]
        public void EstimatePcu_Zero_ReturnsZero()
        {
            // Act
            var result = EstimatePcu(0);

            // Assert
            result.Should().Be(0);
        }

        [Fact]
        public void IsDebris_BelowThreshold_ReturnsTrue()
        {
            // Arrange
            int gridPcu = 5;
            int threshold = 10;

            // Act & Assert
            IsDebris(gridPcu, threshold).Should().BeTrue();
        }

        [Fact]
        public void IsDebris_AtThreshold_ReturnsFalse()
        {
            // Arrange
            int gridPcu = 10;
            int threshold = 10;

            // Act & Assert
            IsDebris(gridPcu, threshold).Should().BeFalse();
        }

        [Fact]
        public void IsDebris_AboveThreshold_ReturnsFalse()
        {
            // Arrange
            int gridPcu = 20;
            int threshold = 10;

            // Act & Assert
            IsDebris(gridPcu, threshold).Should().BeFalse();
        }

        [Fact]
        public void DefaultDebrisThreshold_IsConstant()
        {
            // Assert
            ResolveDebrisThreshold(null).Should().Be(DefaultDebrisThreshold);
        }

        [Fact]
        public void DebrisPcuCap_IsConstant()
        {
            // Assert
            IsValidDebrisPcu(DebrisPcuCap - 1).Should().BeTrue();   // just under cap
            IsValidDebrisPcu(DebrisPcuCap).Should().BeFalse();      // at cap is invalid
        }

        [Fact]
        public void Route_ReturnsExpectedLabel()
        {
            // Assert
            string route = Route;
            route.Should().NotBeNullOrEmpty();
            route.Should().Contain("real per-block PCU table");
            route.Should().Contain("832 composites");
            route.Should().Contain("416 defs");
        }
    }
}