use crate::models::{
    billing_mode, AppSettings, BillingResult, DailyCostAttribution, TariffSchedule, TariffTier,
    TierCostLine,
};
use chrono::NaiveDate;

pub struct DailyEnergySlice {
    pub date: NaiveDate,
    pub pc_energy_kwh: f64,
}

pub fn compute_incremental_sample_cost_vnd(
    delta_kwh: f64,
    month_energy_kwh: f64,
    settings: &AppSettings,
    tariff: &TariffSchedule,
) -> f64 {
    if delta_kwh <= 0.0 || !delta_kwh.is_finite() {
        return 0.0;
    }

    let vat_factor = if settings.include_vat {
        1.0 + tariff.vat_rate
    } else {
        1.0
    };

    let unit_rate = match settings.billing_mode {
        billing_mode::FIXED_RATE => settings.fixed_rate_vnd,
        billing_mode::AVERAGE_REFERENCE => tariff.average_reference_rate_vnd.unwrap_or_else(|| {
            if tariff.tiers.is_empty() {
                2159.9037
            } else {
                tariff.tiers.iter().map(|t| t.unit_price_ex_vat_vnd).sum::<f64>()
                    / tariff.tiers.len() as f64
            }
        }),
        billing_mode::HOUSEHOLD_INCREMENTAL | billing_mode::EVN_PROGRESSIVE | _ => {
            let base = if settings.billing_mode == billing_mode::HOUSEHOLD_INCREMENTAL {
                settings.base_household_monthly_kwh.max(0.0)
            } else {
                0.0
            };
            let cumulative = base + month_energy_kwh.max(0.0);
            let mut sorted = tariff.tiers.clone();
            sorted.sort_by(|a, b| {
                a.from_kwh_inclusive
                    .partial_cmp(&b.from_kwh_inclusive)
                    .unwrap_or(std::cmp::Ordering::Equal)
            });
            sorted
                .iter()
                .find(|t| {
                    cumulative >= t.from_kwh_inclusive
                        && t.to_kwh_exclusive.map_or(true, |hi| cumulative < hi)
                })
                .or_else(|| sorted.last())
                .map(|t| t.unit_price_ex_vat_vnd)
                .unwrap_or(1901.0)
        }
    };

    delta_kwh * unit_rate * vat_factor
}

pub fn calculate_cost(
    cycle_start: NaiveDate,
    cycle_end: NaiveDate,
    total_pc_kwh: f64,
    base_household_kwh: f64,
    calc_mode: i32,
    schedule: &TariffSchedule,
    fixed_rate_vnd: f64,
    include_vat: bool,
    daily_slices: &[DailyEnergySlice],
) -> BillingResult {
    let pc_kwh = total_pc_kwh.max(0.0);
    let base_kwh = base_household_kwh.max(0.0);
    let mut tiers = schedule.tiers.clone();
    tiers.sort_by(|a, b| {
        a.tier_number.cmp(&b.tier_number).then_with(|| {
            a.from_kwh_inclusive
                .partial_cmp(&b.from_kwh_inclusive)
                .unwrap_or(std::cmp::Ordering::Equal)
        })
    });

    let (ex_vat_raw, lines) =
        evaluate_ex_vat(calc_mode, schedule, &tiers, fixed_rate_vnd, base_kwh, pc_kwh);
    let vat_raw = if include_vat {
        ex_vat_raw * schedule.vat_rate
    } else {
        0.0
    };

    let total_ex_vat = ex_vat_raw.round();
    let total_inc_vat = (ex_vat_raw + vat_raw).round();
    let total_vat = total_inc_vat - total_ex_vat;

    let daily_attributions = reconcile_daily_costs(
        calc_mode,
        schedule,
        &tiers,
        fixed_rate_vnd,
        base_kwh,
        include_vat,
        daily_slices,
        total_ex_vat,
        total_vat,
    );

    BillingResult {
        cycle_start_date: cycle_start.format("%Y-%m-%d").to_string(),
        cycle_end_date: cycle_end.format("%Y-%m-%d").to_string(),
        total_pc_energy_kwh: pc_kwh,
        base_household_energy_kwh: base_kwh,
        total_cost_ex_vat_vnd: total_ex_vat,
        vat_vnd: total_vat,
        total_cost_inc_vat_vnd: total_inc_vat,
        tier_breakdown: lines,
        daily_attributions,
        calculation_mode: calc_mode,
        tariff_version_id: schedule.version_id.clone(),
    }
}

fn evaluate_ex_vat(
    mode: i32,
    schedule: &TariffSchedule,
    tiers: &[TariffTier],
    fixed_rate_vnd: f64,
    base_kwh: f64,
    pc_kwh: f64,
) -> (f64, Vec<TierCostLine>) {
    match mode {
        billing_mode::FIXED_RATE => {
            let cost = pc_kwh * fixed_rate_vnd;
            (
                cost,
                vec![TierCostLine {
                    tier_number: 1,
                    from_kwh_inclusive: 0.0,
                    to_kwh_exclusive: None,
                    kwh_in_tier: pc_kwh,
                    unit_price_ex_vat_vnd: fixed_rate_vnd,
                    cost_ex_vat_vnd: cost,
                }],
            )
        }
        billing_mode::AVERAGE_REFERENCE => {
            let rate = schedule.average_reference_rate_vnd.unwrap_or_else(|| {
                if tiers.is_empty() {
                    0.0
                } else {
                    tiers.iter().map(|t| t.unit_price_ex_vat_vnd).sum::<f64>() / tiers.len() as f64
                }
            });
            let cost = pc_kwh * rate;
            (
                cost,
                vec![TierCostLine {
                    tier_number: 1,
                    from_kwh_inclusive: 0.0,
                    to_kwh_exclusive: None,
                    kwh_in_tier: pc_kwh,
                    unit_price_ex_vat_vnd: rate,
                    cost_ex_vat_vnd: cost,
                }],
            )
        }
        billing_mode::HOUSEHOLD_INCREMENTAL => {
            let (comb_cost, comb_lines) = evaluate_progressive(tiers, base_kwh + pc_kwh);
            let (base_cost, base_lines) = evaluate_progressive(tiers, base_kwh);
            let diff_lines = comb_lines
                .iter()
                .zip(base_lines.iter())
                .map(|(c, b)| TierCostLine {
                    tier_number: c.tier_number,
                    from_kwh_inclusive: c.from_kwh_inclusive,
                    to_kwh_exclusive: c.to_kwh_exclusive,
                    kwh_in_tier: (c.kwh_in_tier - b.kwh_in_tier).max(0.0),
                    unit_price_ex_vat_vnd: c.unit_price_ex_vat_vnd,
                    cost_ex_vat_vnd: (c.cost_ex_vat_vnd - b.cost_ex_vat_vnd).max(0.0),
                })
                .collect();
            ((comb_cost - base_cost).max(0.0), diff_lines)
        }
        _ => evaluate_progressive(tiers, pc_kwh),
    }
}

fn evaluate_progressive(tiers: &[TariffTier], total_kwh: f64) -> (f64, Vec<TierCostLine>) {
    let mut lines = Vec::with_capacity(tiers.len());
    let mut total_cost = 0.0;
    for t in tiers {
        let kwh_in_tier = if total_kwh > t.from_kwh_inclusive {
            let upper = t
                .to_kwh_exclusive
                .map_or(total_kwh, |hi| total_kwh.min(hi));
            (upper - t.from_kwh_inclusive).max(0.0)
        } else {
            0.0
        };
        let cost = kwh_in_tier * t.unit_price_ex_vat_vnd;
        total_cost += cost;
        lines.push(TierCostLine {
            tier_number: t.tier_number,
            from_kwh_inclusive: t.from_kwh_inclusive,
            to_kwh_exclusive: t.to_kwh_exclusive,
            kwh_in_tier,
            unit_price_ex_vat_vnd: t.unit_price_ex_vat_vnd,
            cost_ex_vat_vnd: cost,
        });
    }
    (total_cost, lines)
}

#[allow(clippy::too_many_arguments)]
fn reconcile_daily_costs(
    mode: i32,
    schedule: &TariffSchedule,
    tiers: &[TariffTier],
    fixed_rate_vnd: f64,
    base_kwh: f64,
    include_vat: bool,
    slices: &[DailyEnergySlice],
    target_ex_vat: f64,
    target_vat: f64,
) -> Vec<DailyCostAttribution> {
    if slices.is_empty() {
        return Vec::new();
    }

    let mut raw_ex = Vec::with_capacity(slices.len());
    let mut raw_vat = Vec::with_capacity(slices.len());
    let mut cum = 0.0;

    for s in slices {
        let prev = cum;
        let next = prev + s.pc_energy_kwh.max(0.0);
        cum = next;

        let (c_curr, _) = evaluate_ex_vat(mode, schedule, tiers, fixed_rate_vnd, base_kwh, next);
        let (c_prev, _) = evaluate_ex_vat(mode, schedule, tiers, fixed_rate_vnd, base_kwh, prev);
        let d_ex = (c_curr - c_prev).max(0.0);
        raw_ex.push(d_ex);
        raw_vat.push(if include_vat { d_ex * schedule.vat_rate } else { 0.0 });
    }

    let rec_ex = allocate_largest_remainder(&raw_ex, target_ex_vat);
    let rec_vat = allocate_largest_remainder(&raw_vat, target_vat);

    slices
        .iter()
        .enumerate()
        .map(|(i, s)| DailyCostAttribution {
            date: s.date.format("%Y-%m-%d").to_string(),
            pc_energy_kwh: s.pc_energy_kwh,
            cost_ex_vat_vnd: rec_ex[i],
            vat_vnd: rec_vat[i],
            cost_inc_vat_vnd: rec_ex[i] + rec_vat[i],
        })
        .collect()
}

fn allocate_largest_remainder(raw: &[f64], target_sum: f64) -> Vec<f64> {
    let n = raw.len();
    let mut result = vec![0.0; n];
    if n == 0 {
        return result;
    }
    let target = target_sum.round() as i64;
    if target <= 0 {
        return result;
    }

    let raw_sum: f64 = raw.iter().sum();
    let scaled: Vec<f64> = if raw_sum > 0.0 {
        let scale = target_sum / raw_sum;
        raw.iter().map(|v| v * scale).collect()
    } else {
        vec![0.0; n]
    };

    let mut floor_sum: i64 = 0;
    let mut remainders: Vec<(usize, f64)> = Vec::with_capacity(n);
    for (i, &val) in scaled.iter().enumerate() {
        let fl = val.floor() as i64;
        result[i] = fl as f64;
        floor_sum += fl;
        remainders.push((i, val - fl as f64));
    }

    let delta = target - floor_sum;
    remainders.sort_by(|a, b| {
        b.1.partial_cmp(&a.1)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.0.cmp(&b.0))
    });

    if delta > 0 {
        for k in 0..(delta as usize) {
            result[remainders[k % n].0] += 1.0;
        }
    } else if delta < 0 {
        for k in 0..((-delta) as usize) {
            let idx = remainders[k % n].0;
            if result[idx] > 0.0 {
                result[idx] -= 1.0;
            }
        }
    }

    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::models::{billing_mode, create_decision_2892_seed};
    use chrono::NaiveDate;

    #[test]
    fn evn_5_tier_progressive_exact() {
        let seed = create_decision_2892_seed();
        let d1 = NaiveDate::from_ymd_opt(2026, 12, 1).unwrap();
        let d2 = NaiveDate::from_ymd_opt(2026, 12, 2).unwrap();
        let slices = vec![
            DailyEnergySlice { date: d1, pc_energy_kwh: 150.0 },
            DailyEnergySlice { date: d2, pc_energy_kwh: 100.0 },
        ];
        // 250 kWh: 100*1901 + 100*2289 + 50*2894 = 190100 + 228900 + 144700 = 563700 ex-VAT
        // + 8% VAT = 608796
        let res = calculate_cost(
            d1, d2, 250.0, 0.0, billing_mode::EVN_PROGRESSIVE, &seed, 3000.0, true, &slices,
        );
        assert_eq!(res.total_cost_ex_vat_vnd, 563_700.0);
        assert_eq!(res.total_cost_inc_vat_vnd, 608_796.0);
        let daily_sum: f64 = res.daily_attributions.iter().map(|a| a.cost_inc_vat_vnd).sum();
        assert_eq!(daily_sum, res.total_cost_inc_vat_vnd);
    }

    #[test]
    fn household_incremental_marginal_cost() {
        let seed = create_decision_2892_seed();
        let d1 = NaiveDate::from_ymd_opt(2026, 12, 1).unwrap();
        let slices = vec![DailyEnergySlice { date: d1, pc_energy_kwh: 100.0 }];
        // Base 300 kWh + 100 kWh PC = 400 kWh -> all 100 kWh falls in tier 3 (2894 VND/kWh)
        let res = calculate_cost(
            d1, d1, 100.0, 300.0, billing_mode::HOUSEHOLD_INCREMENTAL, &seed, 3000.0, false, &slices,
        );
        assert_eq!(res.total_cost_ex_vat_vnd, 289_400.0);
    }
}

