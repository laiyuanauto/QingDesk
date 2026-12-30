use serde::{Deserialize, Serialize};
use std::f64::consts::TAU;

#[derive(Clone, Copy, Debug, Default, Deserialize, Serialize)]
#[serde(rename_all = "PascalCase")]
pub(super) struct Point {
    pub x: f64,
    pub y: f64,
}
impl Point {
    pub fn at(x: i32, y: i32) -> Self {
        Self {
            x: x as f64,
            y: y as f64,
        }
    }
    pub fn dist(self, p: Self) -> f64 {
        (self.x - p.x).hypot(self.y - p.y)
    }
}
pub const SHAPES: [&str; 8] = ["圆", "←", "→", "↑", "↓", "L", "V", "Z"];
pub fn preset(index: usize) -> Vec<Point> {
    let points: &[(i32, i32)] = match index {
        1 => &[(200, 100), (20, 100)],
        2 => &[(20, 100), (200, 100)],
        3 => &[(100, 200), (100, 20)],
        4 => &[(100, 20), (100, 200)],
        5 => &[(30, 20), (30, 180), (190, 180)],
        6 => &[(20, 20), (100, 180), (180, 20)],
        7 => &[(20, 20), (180, 20), (20, 180), (180, 180)],
        _ => {
            return (0..=64)
                .map(|i| {
                    let angle = i as f64 * TAU / 64.;
                    Point {
                        x: 100. + 80. * angle.sin(),
                        y: 100. - 80. * angle.cos(),
                    }
                })
                .collect()
        }
    };
    points.iter().map(|&(x, y)| Point::at(x, y)).collect()
}
const N: usize = 64;
pub struct Shape {
    samples: [Point; N],
    gap: f64,
    minor: f64,
    pub length: f64,
}
impl Shape {
    pub fn new(points: &[Point]) -> Option<Self> {
        if !(2..=10000).contains(&points.len()) {
            return None;
        }
        let length = points.windows(2).map(|w| w[0].dist(w[1])).sum::<f64>();
        if !length.is_finite() || length < 0.001 {
            return None;
        }
        let mut samples = [Point::default(); N];
        let mut segment = 1;
        let mut start = 0.;
        let mut span = points[0].dist(points[1]);
        let (mut left, mut right, mut top, mut bottom) = (
            f64::INFINITY,
            f64::NEG_INFINITY,
            f64::INFINITY,
            f64::NEG_INFINITY,
        );
        let mut center = Point::default();
        for (i, p) in samples.iter_mut().enumerate() {
            let distance = length * (i as f64 / (N - 1) as f64);
            while segment < points.len() - 1 && start + span < distance {
                start += span;
                segment += 1;
                span = points[segment - 1].dist(points[segment]);
            }
            let t = if span < 1e-6 {
                0.
            } else {
                (distance - start) / span
            };
            let (a, b) = (points[segment - 1], points[segment]);
            p.x = a.x + (b.x - a.x) * t;
            p.y = a.y + (b.y - a.y) * t;
            left = left.min(p.x);
            right = right.max(p.x);
            top = top.min(p.y);
            bottom = bottom.max(p.y);
            center.x += p.x / N as f64;
            center.y += p.y / N as f64;
        }
        let size = (right - left).max(bottom - top);
        if size < 1e-6 || !size.is_finite() {
            return None;
        }
        for p in &mut samples {
            p.x = (p.x - center.x) / size;
            p.y = (p.y - center.y) / size;
            if !p.x.is_finite() || !p.y.is_finite() {
                return None;
            }
        }
        Some(Self {
            gap: samples[0].dist(samples[N - 1]),
            minor: (right - left).min(bottom - top) / size,
            samples,
            length,
        })
    }

    pub fn score(&self, template: &Self) -> f64 {
        let mut best = self
            .samples
            .iter()
            .zip(template.samples)
            .map(|(p, q)| p.dist(q))
            .sum::<f64>();
        // A closed template can be drawn in either direction from any starting point.
        if self.gap <= 0.48 && self.minor >= 0.42 && template.gap <= 0.18 && template.minor >= 0.45
        {
            let n = N - 1;
            for shift in 0..n {
                let (mut cw, mut ccw) = (0., 0.);
                for (i, p) in self.samples.iter().enumerate() {
                    cw += p.dist(template.samples[(shift + i) % n]);
                    ccw += p.dist(template.samples[(shift + n - i) % n]);
                    if cw >= best && ccw >= best {
                        break;
                    }
                }
                best = best.min(cw).min(ccw);
            }
        }
        (1. - best / N as f64 / 0.7).clamp(0., 1.)
    }
    pub fn similar(&self, other: &Self) -> f64 {
        self.score(other).max(other.score(self))
    }
}

pub fn recognize<'a>(
    points: &[Point],
    rules: impl Iterator<Item = (usize, &'a [Point])>,
    minimum: f64,
    threshold: f64,
) -> Result<usize, &'static str> {
    let shape = Shape::new(points)
        .filter(|s| s.length >= minimum)
        .ok_or("轨迹太短，请画大一些")?;
    let (mut first, mut second, mut index) = (0., 0_f64, 0);
    for (i, rule) in rules {
        let Some(template) = Shape::new(rule) else {
            continue;
        };
        let score = shape.score(&template);
        if score > first {
            second = first;
            first = score;
            index = i
        } else {
            second = second.max(score)
        }
    }
    if first < threshold {
        Err("未匹配到手势")
    } else if first - second < 0.055 {
        Err("手势相似，未执行")
    } else {
        Ok(index)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn translated_reversed_ring_and_directional_strokes() {
        let shapes: Vec<_> = (0..8).map(preset).collect();
        let classify = |sample: &[Point]| {
            recognize(
                sample,
                shapes.iter().map(Vec::as_slice).enumerate(),
                45.,
                0.80,
            )
        };
        for (i, v) in shapes.iter().enumerate() {
            assert_eq!(classify(v), Ok(i))
        }
        let mut ring = shapes[0][..64].to_vec();
        ring.rotate_left(18);
        ring.reverse();
        ring.push(ring[0]);
        for point in &mut ring {
            point.x = point.x * 2. - 1800.;
            point.y = point.y * 2. + 140.
        }
        assert_eq!(classify(&ring), Ok(0));
        assert!(classify(&[Point::at(0, 0), Point::at(10, 0)]).is_err());
    }

    #[test]
    fn rejects_ambiguous_and_invalid_samples() {
        let p = preset(1);
        assert!(recognize(
            &p,
            [(1, p.as_slice()), (2, p.as_slice())].into_iter(),
            20.,
            0.8
        )
        .is_err());
        assert!(Shape::new(&[Point::default(); 8]).is_none());
        assert!(Shape::new(&[Point::default(), Point { x: f64::NAN, y: 0. }]).is_none());
    }
}
