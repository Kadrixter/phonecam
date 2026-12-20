package pl.kadrixter.phonecam.media

import org.junit.Assert.assertEquals
import org.junit.Test

class FpsRangePickerTest {
    private val ranges = listOf(15 to 15, 7 to 30, 15 to 30, 30 to 30, 24 to 24, 60 to 60)

    @Test
    fun prefersFixedRange() {
        assertEquals(30 to 30, FpsRangePicker.pick(ranges, 30, night = false))
        assertEquals(60 to 60, FpsRangePicker.pick(ranges, 60, night = false))
        assertEquals(24 to 24, FpsRangePicker.pick(ranges, 24, night = false))
    }

    @Test
    fun nightPrefersLowestMinimum() {
        assertEquals(7 to 30, FpsRangePicker.pick(ranges, 30, night = true))
        assertEquals(15 to 15, FpsRangePicker.pick(ranges, 15, night = true))
    }

    @Test
    fun fallsBackToNarrowestContainingRange() {
        val r = listOf(15 to 30, 10 to 60)
        assertEquals(15 to 30, FpsRangePicker.pick(r, 24, night = false))
        assertEquals(10 to 60, FpsRangePicker.pick(r, 60, night = false))
        assertEquals(15 to 30, FpsRangePicker.pick(listOf(15 to 30), 120, night = false))
    }
}
